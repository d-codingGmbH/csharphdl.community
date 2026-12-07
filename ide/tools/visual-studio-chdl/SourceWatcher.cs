using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Threading;

namespace Chdl.VisualStudio
{
    // File callbacks touch no WPF/IDE object. At most one checked UI callback is queued.
    internal sealed class SourceWatcher : IDisposable
    {
        private readonly List<FileSystemWatcher> watchers = new List<FileSystemWatcher>();
        private readonly JoinableTaskFactory factory;
        private readonly Action check;
        private int pending, disposed;
        internal SourceWatcher(JoinableTaskFactory factory, IEnumerable<string> files, Action check)
        {
            this.factory = factory; this.check = check;
            try
            {
                foreach (string path in files)
                {
                    var watcher = new FileSystemWatcher(Path.GetDirectoryName(path), Path.GetFileName(path)) { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName };
                    watchers.Add(watcher); FileSystemEventHandler changed = (s, e) => Queue();
                    watcher.Changed += changed; watcher.Created += changed; watcher.Deleted += changed; watcher.Renamed += (s, e) => Queue(); watcher.Error += (s, e) => Queue(); watcher.EnableRaisingEvents = true;
                }
            }
            catch { Dispose(); throw; }
        }
        private void Queue()
        {
            if (Volatile.Read(ref disposed) != 0 || Interlocked.Exchange(ref pending, 1) != 0) return;
            var work = factory.RunAsync(async () => { await factory.SwitchToMainThreadAsync(); Interlocked.Exchange(ref pending, 0); if (Volatile.Read(ref disposed) == 0) check(); });
            var observed = work.Task.ContinueWith(t => { var ignored = t.Exception; }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
        public void Dispose() { Interlocked.Exchange(ref disposed, 1); foreach (var watcher in watchers) watcher.Dispose(); watchers.Clear(); }
    }
}
