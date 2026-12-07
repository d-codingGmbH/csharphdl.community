using System.Globalization;
using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda;

/// <summary>Output is bounded before growth/copy; never falls back to the old
/// protocol Seal's one-MiB reader. The canonical spelling is the protocol spelling.</summary>
internal static class BoardEdaJson
{
    internal static string Serialize(object value,int maximum)
    {using var stream=new LimitedStream(maximum);JsonSerializer.Serialize(stream,value,value.GetType());return stream.Text();}
    internal static string Canonical(JsonElement element,int maximum)
    {using var stream=new LimitedStream(maximum);Write(element,stream,0);return stream.Text();}
    internal static JsonElement Seal(JsonElement payload,int maximum)
    {
        BoardEdaData.Require(payload.ValueKind==JsonValueKind.Object&&!payload.TryGetProperty("recordIntegrity",out _),"R1JsonSeal");
        string text=Canonical(payload,maximum-200);string hash=BoardEdaData.Hash(text);
        using var output=new LimitedStream(maximum);output.Ascii(text[..^1]);output.Ascii(",\"recordIntegrity\":{\"algorithm\":\"sha256\",\"payloadHash\":\"");output.Ascii(hash);output.Ascii("\"}}");
        return CanonicalJson.Parse(output.Text(),maximum);
    }
    private static void Write(JsonElement e,LimitedStream stream,int depth)
    {
        BoardEdaData.Require(depth<=32,"R1JsonDepth");
        switch(e.ValueKind)
        {
            case JsonValueKind.Object:
                stream.WriteByte((byte)'{');bool first=true;
                foreach(var p in e.EnumerateObject().OrderBy(p=>p.Name,StringComparer.Ordinal)){if(!first)stream.WriteByte((byte)',');first=false;stream.Quoted(p.Name);stream.WriteByte((byte)':');Write(p.Value,stream,depth+1);}stream.WriteByte((byte)'}');break;
            case JsonValueKind.Array:
                stream.WriteByte((byte)'[');bool item=true;foreach(var x in e.EnumerateArray()){if(!item)stream.WriteByte((byte)',');item=false;Write(x,stream,depth+1);}stream.WriteByte((byte)']');break;
            case JsonValueKind.String:stream.Quoted(e.GetString()!);break;
            case JsonValueKind.Number:BoardEdaData.Require(e.TryGetInt64(out long number),"R1JsonInteger");stream.Ascii(number.ToString(CultureInfo.InvariantCulture));break;
            case JsonValueKind.True:stream.Ascii("true");break;case JsonValueKind.False:stream.Ascii("false");break;case JsonValueKind.Null:stream.Ascii("null");break;
            default:throw BoardEdaData.Error("R1JsonShape");
        }
    }
    private sealed class LimitedStream(int maximum):Stream
    {
        private byte[] buffer=new byte[Math.Min(256,maximum)];private int length;
        private void Ensure(int extra)
        {BoardEdaData.Require(extra>=0&&length<=maximum-extra,"R1JsonLimit");int size=length+extra;if(size>buffer.Length){int capacity=Math.Min(maximum,Math.Max(size,checked(buffer.Length*2)));var next=new byte[capacity];Buffer.BlockCopy(buffer,0,next,0,length);buffer=next;}}
        public override void Write(ReadOnlySpan<byte> value){Ensure(value.Length);value.CopyTo(buffer.AsSpan(length));length+=value.Length;}
        public override void Write(byte[] value,int offset,int count)=>Write(value.AsSpan(offset,count));
        public override void WriteByte(byte value){Ensure(1);buffer[length++]=value;}
        internal void Ascii(string value){Ensure(value.Length);foreach(char c in value){BoardEdaData.Require(c<=127,"R1JsonAscii");buffer[length++]=(byte)c;}}
        internal void Quoted(string value)
        {
            _=BoardEdaData.Utf8.GetByteCount(value);long size=2;
            foreach(char c in value)size+=c is '"' or '\\' or '\b' or '\f' or '\n' or '\r' or '\t'?2:c is <' ' or >'~'?6:1;
            BoardEdaData.Require(size<=maximum-length,"R1JsonLimit");Ensure((int)size);WriteByte((byte)'"');const string hex="0123456789abcdef";
            foreach(char c in value)
            {
                string? escape=c switch{'"'=>"\\\"",'\\'=>"\\\\",'\b'=>"\\b",'\f'=>"\\f",'\n'=>"\\n",'\r'=>"\\r",'\t'=>"\\t",_=>null};
                if(escape is not null)Ascii(escape);
                else if(c is <' ' or >'~'){WriteByte((byte)'\\');WriteByte((byte)'u');for(int shift=12;shift>=0;shift-=4)WriteByte((byte)hex[(c>>shift)&15]);}
                else WriteByte((byte)c);
            }
            WriteByte((byte)'"');
        }
        internal string Text()=>BoardEdaData.Utf8.GetString(buffer.AsSpan(0,length));
        public override bool CanRead=>false;public override bool CanSeek=>false;public override bool CanWrite=>true;public override long Length=>length;
        public override long Position{get=>length;set=>throw new NotSupportedException();}public override void Flush(){}
        public override int Read(byte[] buffer,int offset,int count)=>throw new NotSupportedException();public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();public override void SetLength(long value)=>throw new NotSupportedException();
    }
}
internal sealed class BoardEdaTextBudget(int maximum)
{
    private int used;
    internal void Charge(string value){int count=BoardEdaData.Utf8.GetByteCount(value);BoardEdaData.Require(count<=maximum-used,"R1TimingRenderLimit");used+=count;}
}
internal sealed class BoardEdaTextBuffer
{
    private readonly StringBuilder text=new();private readonly BoardEdaTextBudget budget;
    internal BoardEdaTextBuffer(BoardEdaTextBudget budget,string initial){this.budget=budget;Append(initial);}
    internal BoardEdaTextBuffer Append(string? value){if(value is not null){budget.Charge(value);text.Append(value);}return this;}
    internal BoardEdaTextBuffer Append(char value)=>Append(value.ToString());
    internal BoardEdaTextBuffer Append(object? value)=>Append(value?.ToString());
    internal BoardEdaTextBuffer AppendJoin<T>(char separator,IEnumerable<T> values){bool first=true;foreach(T value in values){if(!first)Append(separator);first=false;Append(value);}return this;}
    public override string ToString()=>text.ToString();
}
