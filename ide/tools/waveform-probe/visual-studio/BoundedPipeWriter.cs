using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Chdl.VisualStudio.Transport
{
    // Independent writer prevents a full stdin pipe from stopping stdout drainage.
    internal sealed class BoundedPipeWriter
    {
        private readonly BlockingCollection<string> queue=new BlockingCollection<string>(8);
        private readonly StreamWriter writer;
        private volatile bool stopped;
        private int submitted,completed,discarded;
        internal int Submitted{get{return Volatile.Read(ref submitted);}}
        internal int Completed{get{return Volatile.Read(ref completed);}}
        internal int Discarded{get{return Volatile.Read(ref discarded);}}
        internal bool HasExited{get{return Worker.IsCompleted;}}
        internal Task Worker{get;}
        internal BoundedPipeWriter(Stream stream,Action<Exception> failed)
        {
            writer=new StreamWriter(stream,new UTF8Encoding(false,true)){AutoFlush=true};
            Worker=Task.Run(()=>
            {
                try{foreach(var text in queue.GetConsumingEnumerable()){if(stopped){Interlocked.Increment(ref discarded);continue;}writer.WriteLine(text);Interlocked.Increment(ref completed);}}
                catch(Exception error){if(!stopped)failed(error);}
            });
        }
        internal void Enqueue(string text)
        {
            if(stopped)throw new InvalidOperationException("ClosedView");
            if(Encoding.UTF8.GetByteCount(text)>1048576)throw new InvalidDataException("Private command exceeds1MiB.");
            if(!queue.TryAdd(text))throw new InvalidDataException("PendingLimit");
            Interlocked.Increment(ref submitted);
        }
        internal void Stop(){stopped=true;queue.CompleteAdding();}
        internal void CloseStream(){writer.BaseStream.Close();}
    }
}
