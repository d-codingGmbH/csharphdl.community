using System;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace Chdl.VisualStudio
{
    // The explicit project view publishes editor/build invalidation across the
    // testhost boundary. This is private operator state, never project evidence.
    internal sealed class TestScope
    {
        internal const string Owner = "m27-vstest-v1";
        // This offline service reopens the compiled source generation. The
        // editor epoch below guards in-flight work independently; content and
        // compiler identities bind test cases across an unchanged rebuild.
        internal const long CompiledGeneration = 1;
        internal readonly long Generation;
        internal readonly bool Dirty;
        internal TestScope(LocalRegistration registration)
        {
            ProjectWire.Need(File.Exists(PathFor(registration)), "Open Tools > C# HDL > Registered Hardware Project and refresh the current registered hardware project before using its tests.");
            using (var document = ProjectWire.Parse(ProjectFiles.Read(PathFor(registration), 4096), 4096))
            {
                var value = document.RootElement; ProjectWire.Closed(value, "schema", "generation", "dirty");
                ProjectWire.Need(ProjectWire.Text(value, "schema") == "chdl.services.m27.test-scope.v1", "Unsupported test scope.");
                long generation;
                ProjectWire.Need(value.GetProperty("generation").TryGetInt64(out generation) && generation > 0, "Invalid test source generation.");
                Generation = generation; Dirty = value.GetProperty("dirty").GetBoolean() || File.Exists(DirtyPath(registration));
            }
        }
        private static string PathFor(LocalRegistration registration) { return Path.Combine(registration.WorkRoot, "test-scope.json"); }
        private static string DirtyPath(LocalRegistration registration) { return ProjectFiles.Physical(Path.Combine(registration.WorkRoot, "test-scope.dirty")); }
        internal static long Publish(LocalRegistration registration, bool dirty, bool advance)
        {
            string marker = DirtyPath(registration);
            // Establish denial before replacing JSON. A failed replacement must
            // not leave the previous clean epoch usable in another process.
            if (dirty) using (new FileStream(marker, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { }
            long generation = File.Exists(PathFor(registration)) ? new TestScope(registration).Generation : 1;
            if (advance) generation = checked(generation + 1);
            ProjectFiles.WriteJson(PathFor(registration), new { schema = "chdl.services.m27.test-scope.v1", generation, dirty });
            // Reopen only after the complete fresh JSON publication succeeds.
            if (!dirty) File.Delete(marker);
            return generation;
        }
        internal void RequireCurrent(LocalRegistration registration)
        {
            var now = new TestScope(registration);
            ProjectWire.Need(!Dirty && !now.Dirty && Generation == now.Generation, "Native test results are stale. Save, build, and refresh C# HDL Project before discovery or execution.");
        }
    }
}
