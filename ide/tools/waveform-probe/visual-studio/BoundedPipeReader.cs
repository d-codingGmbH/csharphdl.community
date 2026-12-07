using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace Chdl.VisualStudio.Transport
{
    // StreamReader.ReadAsync may try to fill a character block across a complete frame.
    // Read available bytes instead: a reply never depends on a later request to unblock it.
    internal sealed class BoundedPipeReader
    {
        private readonly Stream stream;
        private readonly byte[] chunk=new byte[4096];
        private readonly MemoryStream frame=new MemoryStream();
        private readonly UTF8Encoding utf8=new UTF8Encoding(false,true);
        private int next,count;
        internal BoundedPipeReader(Stream stream){this.stream=stream;}
        internal async Task<string> ReadAsync()
        {
            while(true)
            {
                while(next<count)
                {
                    byte value=chunk[next++];
                    if(value==10){var bytes=frame.ToArray();frame.SetLength(0);return utf8.GetString(bytes);}
                    if(frame.Length>=262144)throw new InvalidDataException("Private reply exceeds256KiB.");
                    frame.WriteByte(value);
                }
                next=0;count=await stream.ReadAsync(chunk,0,chunk.Length);
                if(count==0){if(frame.Length!=0)throw new InvalidDataException("Truncated private reply.");return null;}
            }
        }
    }
}
