using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;

namespace Chdl.VisualStudio
{
    // Keep the sole stdout reader independent of editor callbacks and stdin
    // writes. One worker preserves callback order; at most four callbacks wait
    // while a consumed reply's worker is still completing its local postlude.
    internal sealed class CompositionEditorCallbacks
    {
        private readonly object gate = new object();
        private long lastId;
        private sealed class Reply
        {
            internal Func<bool> CurrentOwner;
            internal Func<Task> Execute;
            internal Action<Exception> Failed;
        }
        private readonly Queue<Reply> waiting = new Queue<Reply>();
        private bool running;
        private int abandoned;
        private bool ended;
        private Exception failure;
        private Task worker = Task.CompletedTask;

        internal int Active { get { lock (gate) return running ? 1 : 0; } }
        internal int Queued { get { lock (gate) return waiting.Count; } }
        internal int Abandoned { get { lock (gate) return abandoned; } }
        internal void Dispatch(string id, Func<bool> currentOwner, Func<Task> reply, Action<Exception> failed)
        {
            long number;
            if (id == null || !id.StartsWith("editor/", StringComparison.Ordinal) ||
                !long.TryParse(id.Substring(7), NumberStyles.None, CultureInfo.InvariantCulture, out number) ||
                number < 1 || number > 9999999999L || id != "editor/" + number.ToString(CultureInfo.InvariantCulture))
                throw new InvalidDataException("Foreign native composition editor callback ID.");
            lock (gate)
            {
                if (ended || failure != null) throw new InvalidOperationException("The native composition editor callback owner ended.");
                if (number != lastId + 1) throw new InvalidDataException("Foreign or duplicate native composition editor callback ID.");
                if (waiting.Count >= 4) throw new InvalidDataException("Native composition waiting editor callback limit.");
                lastId = number;
                waiting.Enqueue(new Reply { CurrentOwner = currentOwner, Execute = reply, Failed = failed });
                // Never run callback work on the stdout reader, including the
                // part before its first await. Exactly one worker drains FIFO.
                if (!running) { running = true; worker = Task.Run(RunAsync); }
            }
        }
        private async Task RunAsync()
        {
            while (true)
            {
                Reply next;
                lock (gate)
                {
                    if (failure != null)
                    {
                        // The owning reader has failed. Account for queued work
                        // without issuing more editor calls or writes after it.
                        abandoned += waiting.Count; waiting.Clear(); running = false; return;
                    }
                    if (waiting.Count == 0) { running = false; return; }
                    next = waiting.Dequeue();
                }
                try
                {
                    if (!next.CurrentOwner()) throw new InvalidOperationException("The native composition editor callback belongs to a retired owner.");
                    await next.Execute().ConfigureAwait(false);
                    if (!next.CurrentOwner()) throw new InvalidOperationException("The native composition editor callback owner changed before completion.");
                }
                catch (Exception error)
                {
                    lock (gate) { if (failure == null) failure = error; }
                    try { next.Failed(error); }
                    catch (Exception reporting) { lock (gate) { if (failure == null) failure = reporting; } }
                }
            }
        }
        internal void End() { lock (gate) ended = true; }
        internal async Task DrainAsync()
        {
            Task pending; lock (gate) pending = worker;
            await pending.ConfigureAwait(false);
            Exception error; lock (gate) error = failure;
            if (error != null) throw error;
        }
    }
}
