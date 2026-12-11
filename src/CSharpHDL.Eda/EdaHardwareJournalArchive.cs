namespace CSharpHDL.Eda;

public sealed partial class EdaHardwareProgrammer
{
    private const string ArchiveSealSchema = "chdl.eda.hardware.archive.v1";
    private const long MaximumJournalBytes = 1073741824;
    private string ArchiveRoot => Path.Combine(root, ".archive");
    private string ArchiveIndexRoot => Path.Combine(root, ".archive-index");
    private string ArchivedActionPath(Guid id) => Path.Combine(ArchiveRoot, id.ToString("D"));
    private string ArchiveSealPath(Guid id) => Path.Combine(ArchiveIndexRoot, id.ToString("D") + ".json");

    private sealed record ArchiveSeal(string Schema, Guid OwnerId, Guid ActionId, Guid AttemptId,
        string RequestHash, string StatusHash, EdaJobArtifact[] Files);

    private EdaHardwareActionRecord? ReadAction(Guid id) => ReadRetained(id, (_, record) => record);

    private T QueryAction<T>(Guid id, Func<string, EdaHardwareActionRecord, T> read)
    {
        CheckId(id);
        if (!Directory.Exists(root)) throw Error("HardwareAbsentAction");
        CheckOwner();
        return ReadRetained(id, (dir, record) => read(dir, record ?? throw Error("HardwareAbsentAction")));
    }

    private T ReadRetained<T>(Guid id, Func<string, EdaHardwareActionRecord?, T> read)
    {
        string active = ActionPath(id), archive = ArchivedActionPath(id);
        string sealPath = ArchiveSealPath(id);
        EdaJobFiles.RejectLinks(archive);
        EdaJobFiles.RejectLinks(sealPath);
        if (File.Exists(archive) || Directory.Exists(sealPath)) throw Error("HardwareArchiveIntegrity");
        if (!Directory.Exists(archive))
        {
            try
            {
                var activeRecord = ReadActionAt(id, active);
                if (activeRecord is null && File.Exists(sealPath)) throw Error("HardwareArchiveIntegrity");
                var result = read(active, activeRecord);
                if (!Directory.Exists(archive)) return result;
            }
            catch (Exception error) when (error is (IOException or EdaJobException) &&
                !Directory.Exists(active) && Directory.Exists(archive))
            {
                // A passive reader can race with the atomic directory move.
            }
        }
        if (Directory.Exists(active)) throw Error("HardwareArchiveConflict");
        if (!File.Exists(sealPath)) throw Error("HardwareArchiveIntegrity");
        var seal = EdaJobFiles.ReadWrapped<ArchiveSeal>(sealPath);
        var record = ReadActionAt(id, archive) ?? throw Error("HardwareArchiveIntegrity");
        if (seal.Schema != ArchiveSealSchema || seal.OwnerId != options.OwnerId || seal.ActionId != id ||
            seal.AttemptId != record.AttemptId || seal.RequestHash != record.Request.Identity ||
            seal.StatusHash != record.Status.Identity || !Archivable(record) ||
            seal.Files is null || !seal.Files.SequenceEqual(SealFiles(archive, CancellationToken.None)))
            throw Error("HardwareArchiveIntegrity");
        return read(archive, record);
    }

    private static bool Archivable(EdaHardwareActionRecord record) =>
        S(record.Status.Data, "lifecycle") == "Completed" && S(record.Status.Data, "outcome") != "UnknownAfterInterruption";

    private void MakeAdmissionRoom(string deviceId, FileStream target, long reserve, CancellationToken token)
    {
        string archive = ArchiveRoot;
        string index = ArchiveIndexRoot;
        EdaJobFiles.RejectLinks(archive);
        EdaJobFiles.RejectLinks(index);
        if (File.Exists(archive) || File.Exists(index)) throw Error("HardwareArchiveIntegrity");
        string[] active = Directory.EnumerateDirectories(root).Where(dir => dir != archive && dir != index).ToArray();
        long activeBytes = Footprint(root, 2048, "HardwareRetentionLimit", token, archive, index);
        bool Fits(int count, long bytes) => count < options.MaxActions && bytes + reserve <= options.StoreBytes;
        if (Fits(active.Length, activeBytes)) return;
        if (reserve > options.StoreBytes || options.ArchiveBytes == 0) throw Error("HardwareRetentionLimit");

        long archivedBytes = (Directory.Exists(archive) ? Footprint(archive, 131072, "HardwareArchiveQuota", token) : 0) +
            (Directory.Exists(index) ? Footprint(index, 131072, "HardwareArchiveQuota", token) : 0);
        bool quotaBlocked = archivedBytes >= options.ArchiveBytes;
        int remaining = active.Length;
        foreach (string dir in active.OrderBy(Directory.GetCreationTimeUtc).ThenBy(dir => dir, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(Path.GetFileName(dir), "D", out Guid id) || id == Guid.Empty || dir != ActionPath(id)) continue;
            EdaJobFiles.RejectLinks(dir);
            if (!File.Exists(Path.Combine(dir, "status.json"))) continue;
            var record = ReadActionAt(id, dir);
            if (record is null || !Archivable(record)) continue;
            string recordedDevice = S(record.Request.Data.GetProperty("target"), "deviceId");
            string sessionPath = Path.Combine(dir, ".session");
            try
            {
                using var other = recordedDevice == deviceId ? null : TargetLock(recordedDevice, create: false);
                var lease = ReadLease(other ?? target);
                // The live lease carries the latest configuration and checks this exact
                // session path. Archived entries must never invalidate that protection.
                if (lease is null || S(lease.Value, "session") == sessionPath) continue;
                // The target lease and the journal lock remain held. A terminal
                // entry cannot acquire another guardian after this check.
                using (Lock(sessionPath, create: false)) { }
                var files = SealFiles(dir, token);
                byte[] seal = EdaJobFiles.Wrap(new ArchiveSeal(ArchiveSealSchema, options.OwnerId, id,
                    record.AttemptId, record.Request.Identity, record.Status.Identity, files));
                string sealPath = ArchiveSealPath(id);
                EdaJobFiles.RejectLinks(sealPath);
                long replacedSealBytes = File.Exists(sealPath) ? new FileInfo(sealPath).Length : 0;
                long activeActionBytes = files.Sum(file => file.Bytes);
                long archiveGrowth = activeActionBytes + seal.Length - replacedSealBytes;
                if (archiveGrowth > options.ArchiveBytes - archivedBytes)
                {
                    quotaBlocked = true;
                    continue;
                }
                string destination = ArchivedActionPath(id);
                EdaJobFiles.RejectLinks(destination);
                if (Directory.Exists(destination) || File.Exists(destination)) throw Error("HardwareArchiveConflict");
                Directory.CreateDirectory(archive);
                Directory.CreateDirectory(index);
                FlushDirectory(root);
                Save(sealPath, seal);
                token.ThrowIfCancellationRequested();
                // Publish by a single same-store rename. Before it, the active entry
                // remains readable, including after an interrupted seal write.
                Directory.Move(dir, destination);
                FlushDirectory(archive);
                FlushDirectory(root);
                archivedBytes += archiveGrowth;
                activeBytes -= activeActionBytes;
                if (Fits(--remaining, activeBytes)) return;
            }
            catch (EdaJobException error) when (error.Code == "HardwareLeaseBusy")
            {
                // Occupied, missing or unreconciled lease/session evidence is ineligible.
            }
        }
        if (quotaBlocked) throw new EdaJobException("HardwareArchiveQuota",
            "The archive byte quota cannot retain another completed action. Increase the trusted archive allocation or select another owned journal.");
        throw Error("HardwareRetentionLimit");
    }

    private static EdaJobArtifact[] SealFiles(string dir, CancellationToken token)
    {
        long bytes = 0;
        var artifacts = new List<EdaJobArtifact>();
        foreach (string path in JournalFiles(dir, 2048, "HardwareArchiveLimit", token))
        {
            long length = new FileInfo(path).Length;
            if ((bytes += length) > MaximumJournalBytes || artifacts.Count == 256) throw Error("HardwareArchiveLimit");
            using var stream = EdaJobFiles.OpenBounded(path, length);
            var hash = EdaJobFiles.Hash(stream, length, token);
            if (stream.Position != length || stream.Length != length) throw Error("HardwareArchiveIntegrity");
            artifacts.Add(new(Path.GetRelativePath(dir, path).Replace('\\', '/'), hash, length));
        }
        return artifacts.OrderBy(artifact => artifact.LogicalPath, StringComparer.Ordinal).ToArray();
    }

    private static long Footprint(string dir, int maxEntries, string limitCode, CancellationToken token, params string[] excluded)
        => JournalFiles(dir, maxEntries, limitCode, token, excluded).Sum(path => new FileInfo(path).Length);

    private static IEnumerable<string> JournalFiles(string dir, int maxEntries, string limitCode, CancellationToken token, params string[] excluded)
    {
        int entries = 0;
        return Walk(dir, 0);

        IEnumerable<string> Walk(string directory, int depth)
        {
            if (depth > 8) throw Error(limitCode);
            foreach (string path in Directory.EnumerateFileSystemEntries(directory))
            {
                token.ThrowIfCancellationRequested();
                if (excluded.Contains(path, StringComparer.Ordinal)) continue;
                if (++entries > maxEntries) throw Error(limitCode);
                if (Directory.Exists(path))
                {
                    EdaJobFiles.RejectLinks(path);
                    foreach (string nested in Walk(path, depth + 1)) yield return nested;
                }
                else
                {
                    EdaJobFiles.Regular(path);
                    yield return path;
                }
            }
        }
    }
}
