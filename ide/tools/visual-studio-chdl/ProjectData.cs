using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Chdl.VisualStudio
{
    internal static class ProjectWire
    {
        internal const string Resource = "m25-r1-investigation-v1";
        internal static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        internal static void Need(bool condition, string message) { if (!condition) throw new InvalidDataException(message); }
        internal static JsonDocument Parse(byte[] bytes, int maximum)
        {
            Need(bytes.Length > 0 && bytes.Length <= maximum, "The project message exceeds its byte limit.");
            var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
            try { CheckJson(document.RootElement); return document; } catch { document.Dispose(); throw; }
        }
        private static void CheckJson(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Object)
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in value.EnumerateObject()) { Need(names.Add(property.Name), "Duplicate project JSON field."); Utf8.GetByteCount(property.Name); CheckJson(property.Value); }
            }
            else if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) CheckJson(item);
            else if (value.ValueKind == JsonValueKind.String) Utf8.GetByteCount(value.GetString());
        }
        internal static void Closed(JsonElement value, params string[] names)
        {
            Need(value.ValueKind == JsonValueKind.Object && value.EnumerateObject().Count() == names.Length && names.All(n => value.TryGetProperty(n, out _)), "Closed project data required.");
        }
        internal static string Text(JsonElement value, string name, int maximum = 192)
        {
            var field = value.GetProperty(name); Need(field.ValueKind == JsonValueKind.String, "A project string is missing.");
            string text = field.GetString(); Need(text.Length > 0 && text.Length <= maximum && !text.Any(char.IsControl), "A project string is invalid."); return text;
        }
        internal static string Hash(JsonElement value, string name)
        {
            string hash = Text(value, name, 64); Need(Regex.IsMatch(hash, "^[0-9a-f]{64}$", RegexOptions.CultureInvariant), "An exact SHA-256 identity is required."); return hash;
        }
        internal static int Integer(JsonElement value, string name)
        {
            int number; Need(value.GetProperty(name).TryGetInt32(out number) && number >= 0, "An exact nonnegative integer is required."); return number;
        }
        internal static string Logical(string path)
        {
            Need(!string.IsNullOrEmpty(path) && path.Length <= 1024 && !path.Any(char.IsControl) && !path.Contains(':') && !path.Contains('\\') && !Path.IsPathRooted(path) &&
                path.Split('/').All(p => p.Length > 0 && p != "." && p != ".."), "A bounded relative project path is required."); return path;
        }
    }
    internal sealed class ProjectSpan
    {
        internal readonly string Path, Hash;
        internal readonly int Utf16Length, Start, Length;
        internal ProjectSpan(JsonElement source)
        {
            ProjectWire.Closed(source, "path", "hash", "sourceUtf16Length", "start", "length");
            Path = ProjectWire.Logical(ProjectWire.Text(source, "path", 1024)); Hash = ProjectWire.Hash(source, "hash");
            Utf16Length = ProjectWire.Integer(source, "sourceUtf16Length"); Start = ProjectWire.Integer(source, "start"); Length = ProjectWire.Integer(source, "length");
            ProjectWire.Need(Utf16Length <= 1048576 && Start <= Utf16Length && Length <= Utf16Length - Start, "The exact UTF-16 source span is invalid.");
        }
    }
    internal sealed class ProjectInstance
    {
        internal readonly string Id, Path, Parent, Type;
        internal readonly ProjectSpan Source;
        internal ProjectInstance(JsonElement value)
        {
            ProjectWire.Closed(value, "instanceId", "path", "parentPath", "type", "source");
            Id = ProjectWire.Text(value, "instanceId"); Path = ProjectWire.Logical(ProjectWire.Text(value, "path", 1024)); Type = ProjectWire.Text(value, "type", 1024);
            Parent = value.GetProperty("parentPath").ValueKind == JsonValueKind.Null ? null : ProjectWire.Logical(ProjectWire.Text(value, "parentPath", 1024));
            Source = new ProjectSpan(value.GetProperty("source"));
        }
    }
    internal sealed class ProjectView
    {
        internal readonly string ContextId, Generation;
        internal readonly ProjectInstance[] Instances;
        internal readonly string[] SourceFiles;
        internal readonly JsonElement Data;
        internal ProjectView(JsonElement reply)
        {
            ContextId = ProjectWire.Hash(reply, "contextId"); var data = reply.GetProperty("data");
            ProjectWire.Closed(data, "schema", "project", "hierarchy", "tests", "counters", "sourceFiles");
            ProjectWire.Need(ProjectWire.Text(data, "schema") == "chdl.services.r1.discovery.v1", "Unsupported project data version.");
            var project = data.GetProperty("project");
            ProjectWire.Closed(project, "projectId", "resourceId", "contextId", "sourceGeneration", "contentHash", "sourceCatalogHash", "projectFileHash", "sourceStatus");
            ProjectWire.Text(project, "projectId");
            ProjectWire.Need(ProjectWire.Text(project, "resourceId") == ProjectWire.Resource && ProjectWire.Hash(project, "contextId") == ContextId && ProjectWire.Text(project, "sourceStatus") == "Current", "The project source context is not current.");
            Generation = ProjectWire.Text(project, "sourceGeneration", 19); long generation;
            ProjectWire.Need(long.TryParse(Generation, NumberStyles.None, CultureInfo.InvariantCulture, out generation) && generation > 0 && generation.ToString(CultureInfo.InvariantCulture) == Generation, "An exact positive source generation is required.");
            foreach (string name in new[] { "contentHash", "sourceCatalogHash", "projectFileHash" }) ProjectWire.Hash(project, name);
            var hierarchy = data.GetProperty("hierarchy");
            ProjectWire.Need(hierarchy.ValueKind == JsonValueKind.Array && hierarchy.GetArrayLength() > 0 && hierarchy.GetArrayLength() <= 1024, "A bounded hardware hierarchy is required.");
            Instances = hierarchy.EnumerateArray().Select(v => new ProjectInstance(v)).ToArray();
            ProjectWire.Need(Instances.Select(v => v.Id).Distinct(StringComparer.Ordinal).Count() == Instances.Length && Instances.Select(v => v.Path).Distinct(StringComparer.Ordinal).Count() == Instances.Length, "Repeated hardware instances require distinct identities.");
            var byPath = Instances.ToDictionary(v => v.Path, StringComparer.Ordinal);
            foreach (var item in Instances)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal); var current = item;
                while (current != null)
                {
                    ProjectWire.Need(seen.Add(current.Path), "The hardware hierarchy contains a cycle.");
                    if (current.Parent == null) break;
                    ProjectWire.Need(byPath.ContainsKey(current.Parent), "An instance parent is missing."); current = byPath[current.Parent];
                }
            }
            var files = data.GetProperty("sourceFiles");
            ProjectWire.Need(files.ValueKind == JsonValueKind.Array && files.GetArrayLength() > 0 && files.GetArrayLength() <= 66, "A bounded source inventory is required.");
            SourceFiles = files.EnumerateArray().Select(v => ProjectWire.Logical(v.GetString())).ToArray();
            ProjectWire.Need(SourceFiles.Distinct(StringComparer.Ordinal).Count() == SourceFiles.Length && Instances.All(i => SourceFiles.Contains(i.Source.Path, StringComparer.Ordinal)), "Source inventory and hierarchy differ.");
            var tests = data.GetProperty("tests");
            ProjectWire.Need(tests.ValueKind == JsonValueKind.Array && tests.GetArrayLength() <= 256, "The test declaration inventory is invalid.");
            var testIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var test in tests.EnumerateArray())
            {
                ProjectWire.Closed(test, "id", "label", "instanceId", "instancePath", "signalId", "time", "phase", "definitionSource");
                ProjectWire.Need(testIds.Add(ProjectWire.Text(test, "id")), "Duplicate hardware test declaration."); ProjectWire.Text(test, "label", 512); ProjectWire.Text(test, "signalId");
                string instance = ProjectWire.Text(test, "instanceId"), path = ProjectWire.Text(test, "instancePath", 1024), time = ProjectWire.Text(test, "time", 39);
                ProjectWire.Need(Instances.Any(i => i.Id == instance && i.Path == path) && Regex.IsMatch(time, "^(0|[1-9][0-9]{0,38})$") && BigInteger.Parse(time, CultureInfo.InvariantCulture) <= (BigInteger.One << 128) - 1, "The test source instance or exact time is invalid.");
                ProjectWire.Need(new[] { "Before", "Stimulus", "IntakeSettle", "PreCommit", "Evaluate", "Commit", "Propagate", "Settled", "StartupSettled" }.Contains(ProjectWire.Text(test, "phase")), "Unsupported test observation phase.");
                new ProjectSpan(test.GetProperty("definitionSource"));
            }
            var counters = data.GetProperty("counters"); ProjectWire.Closed(counters, "nativeSessionsStarted", "hdlBuildsStarted");
            ProjectWire.Integer(counters, "nativeSessionsStarted"); ProjectWire.Need(ProjectWire.Integer(counters, "hdlBuildsStarted") == 0, "Discovery reported an unexpected build.");
            Data = data.Clone();
        }
    }
}
