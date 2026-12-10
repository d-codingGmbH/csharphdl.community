using System.Collections.ObjectModel;
using System.Text;
using CSharpHDL.Model;
using CSharpHDL.Traces;

namespace CSharpHDL.Runner.Native;

public sealed class NativeContractException(string code,string message,TraceOperationResult outcome=TraceOperationResult.InvalidRequest):Exception(message)
{public string Code{get;}=code;public TraceOperationResult Outcome{get;}=outcome;}

/// <summary>Trusted app boundary. Read revalidates CURRENT originals and fresh derived sources.
/// Requests cannot install this provider, import a proof, or load an assembly.</summary>
public interface INativeCurrentModel
{
    NativeModelSnapshot Read(CancellationToken cancellationToken=default);
    NativeBufferSelection Select(NativeModelSnapshot expected,string targetKind,string targetId,string instanceId,IrSource source,CancellationToken cancellationToken=default);
}

/// <summary>Immutable data returned by an independently refreshing trusted host.
/// The host obtains the proof fields from current compiler revalidation, never embedded artifact text.</summary>
public sealed class NativeModelSnapshot
{
    public NativeModelSnapshot(ModelDescriptor descriptor,IReadOnlyDictionary<string,string> originalBuffers,
        IReadOnlyDictionary<string,string> generatedBuffers,IReadOnlyDictionary<string,IrSourceFile> currentSources,
        string currentContentHash,string currentConfigurationHash,string sourceProducerFingerprint,long generation=0)
    {
        ArgumentNullException.ThrowIfNull(descriptor);ArgumentNullException.ThrowIfNull(originalBuffers);
        ArgumentNullException.ThrowIfNull(generatedBuffers);ArgumentNullException.ThrowIfNull(currentSources);
        if(generation<0||!Hash(currentContentHash)||!Hash(currentConfigurationHash)||!Hash(sourceProducerFingerprint)||descriptor.ContentHash!=currentContentHash)
            throw new NativeContractException("StaleSource","Current source proof identities do not match the descriptor.",TraceOperationResult.Stale);
        if(originalBuffers.Count is <1 or >NativeLimits.MaximumSourceFiles||generatedBuffers.Count>32||
            originalBuffers.Count+(long)generatedBuffers.Count>NativeLimits.MaximumSourceFiles||currentSources.Count is <1 or >NativeLimits.MaximumSourceFiles)
            throw NativeSourceBufferBudget.Limit();
        var originals=new Dictionary<string,string>(StringComparer.Ordinal);var generated=new Dictionary<string,string>(StringComparer.Ordinal);
        var buffers=new Dictionary<string,string>(StringComparer.Ordinal);var files=new Dictionary<string,IrSourceFile>(StringComparer.Ordinal);
        var budget = new NativeSourceBufferBudget();
        void Copy(IReadOnlyDictionary<string,string> values,Dictionary<string,string> target,int maximum,int fileLimit)
        {
            foreach(var pair in values)
            {
                if(target.Count>=maximum)throw NativeSourceBufferBudget.Limit();
                budget.Add(pair.Key, pair.Value, fileLimit);
                if(!buffers.TryAdd(pair.Key,pair.Value))throw new NativeContractException("SourceCollision","Original and derived paths must be disjoint.");
                target.Add(pair.Key,pair.Value);files.Add(pair.Key,IrSourceFile.FromText(pair.Key,pair.Value));
            }
        }
        Copy(originalBuffers,originals,NativeLimits.MaximumSourceFiles,NativeLimits.MaximumSourceFileBytes);
        Copy(generatedBuffers,generated,32,1048576);
        var proof=new Dictionary<string,IrSourceFile>(StringComparer.Ordinal);
        foreach(var pair in currentSources)
        {
            if(proof.Count>=NativeLimits.MaximumSourceFiles)throw NativeSourceBufferBudget.Limit();
            if(pair.Value is null||pair.Key!=pair.Value.Path||!files.TryGetValue(pair.Key,out var actual)||actual.Hash!=pair.Value.Hash||actual.Utf16Length!=pair.Value.Utf16Length)
                throw new NativeContractException("StaleSource","Fresh proof sources differ from actual current original/derived buffers.",TraceOperationResult.Stale);
            proof.Add(pair.Key,pair.Value);
        }
        Descriptor=descriptor;Generation=generation;CurrentContentHash=currentContentHash;CurrentConfigurationHash=currentConfigurationHash;SourceProducerFingerprint=sourceProducerFingerprint;
        OriginalBuffers=new ReadOnlyDictionary<string,string>(originals);GeneratedBuffers=new ReadOnlyDictionary<string,string>(generated);
        Buffers=new ReadOnlyDictionary<string,string>(buffers);BufferSources=new ReadOnlyDictionary<string,IrSourceFile>(files);Sources=new ReadOnlyDictionary<string,IrSourceFile>(proof);
    }
    public ModelDescriptor Descriptor{get;}public long Generation{get;}
    public string CurrentContentHash{get;}public string CurrentConfigurationHash{get;}public string SourceProducerFingerprint{get;}
    public IReadOnlyDictionary<string,string> OriginalBuffers{get;}public IReadOnlyDictionary<string,string> GeneratedBuffers{get;}public IReadOnlyDictionary<string,string> Buffers{get;}
    public IReadOnlyDictionary<string,IrSourceFile> Sources{get;}public IReadOnlyDictionary<string,IrSourceFile> BufferSources{get;}
    private static bool Hash(string? value)=>value is {Length:64}&&value.All(c=>c is>='0'and<='9'or>='a'and<='f');
}

internal sealed class NativeSourceBufferBudget
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private int count;
    private long characters, bytes;
    internal void Add(string path, string value, int fileLimit)
    {
        TraceWire.CheckPath(path);
        if (count >= NativeLimits.MaximumSourceFiles || value is null || value.Length > fileLimit ||
            value.Length > NativeLimits.MaximumSourceCatalogCharacters - characters) throw Limit();
        int size;
        try { size = Utf8.GetByteCount(value); _ = Utf8.GetByteCount(path); }
        catch (EncoderFallbackException) { throw new NativeContractException("SourceEncoding", "Current buffers require well-formed Unicode."); }
        if (size > fileLimit || size > NativeLimits.MaximumSourceCatalogBytes - bytes) throw Limit();
        count++; characters += value.Length; bytes += size;
    }

    internal static NativeContractException Limit() => new("SourceLimit", "Current buffers exceed the finite M17 source count, UTF-16 or UTF-8 envelope.", TraceOperationResult.ResourceLimit);
}

public sealed record NativeBufferSelection(string TargetKind,string TargetId,string InstanceId,string Path,string SourceHash,int Start,int Length,string SelectedText,long Generation);

/// <summary>Actual in-memory selection. The supplied trusted callback performs fresh compiler/source proof on every Read.</summary>
public sealed class NativeSourceWorkspace:INativeCurrentModel
{
    private readonly object gate=new();
    private readonly Func<ModelDescriptor,IReadOnlyDictionary<string,string>,long,CancellationToken,NativeModelSnapshot> revalidate;
    private ModelDescriptor descriptor;private IReadOnlyDictionary<string,string> originals;private long generation=1;private NativeBufferSelection? selection;
    public NativeSourceWorkspace(ModelDescriptor descriptor,IReadOnlyDictionary<string,string> originalBuffers,
        Func<ModelDescriptor,IReadOnlyDictionary<string,string>,long,CancellationToken,NativeModelSnapshot> revalidate)
    {this.descriptor=descriptor??throw new ArgumentNullException(nameof(descriptor));this.revalidate=revalidate??throw new ArgumentNullException(nameof(revalidate));originals=Originals(originalBuffers);}
    public NativeBufferSelection? Selection{get{lock(gate)return selection;}}
    private static IReadOnlyDictionary<string,string> Originals(IReadOnlyDictionary<string,string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if(values.Count is <1 or >NativeLimits.MaximumSourceFiles)throw NativeSourceBufferBudget.Limit();
        var copy=new Dictionary<string,string>(StringComparer.Ordinal);
        var budget = new NativeSourceBufferBudget();
        foreach(var p in values)
        {
            budget.Add(p.Key, p.Value, NativeLimits.MaximumSourceFileBytes);
            copy.Add(p.Key,p.Value);
        }
        return new ReadOnlyDictionary<string,string>(copy);
    }
    public NativeModelSnapshot Read(CancellationToken cancellationToken=default)
    {
        ModelDescriptor d;IReadOnlyDictionary<string,string> b;long g;
        lock(gate){d=descriptor;b=originals;g=generation;}
        cancellationToken.ThrowIfCancellationRequested();var result=revalidate(d,b,g,cancellationToken);cancellationToken.ThrowIfCancellationRequested();
        if(result.Generation!=g||result.Descriptor.ContentHash!=d.ContentHash||result.OriginalBuffers.Count!=b.Count||b.Any(p=>!result.OriginalBuffers.TryGetValue(p.Key,out var value)||value!=p.Value))
            throw new NativeContractException("StaleSource","Trusted current-source callback returned a different snapshot.",TraceOperationResult.Stale);
        lock(gate)if(generation!=g||!ReferenceEquals(descriptor,d)||!ReferenceEquals(originals,b))throw new NativeContractException("StaleBuffer","Original buffers changed during source revalidation.",TraceOperationResult.Stale);
        return result;
    }
    public void Replace(ModelDescriptor next,IReadOnlyDictionary<string,string> originalBuffers)
    {ArgumentNullException.ThrowIfNull(next);var buffers=Originals(originalBuffers);lock(gate){descriptor=next;originals=buffers;generation=checked(generation+1);selection=null;}}
    public void UpdateBuffer(string path,string text)
    {
        lock(gate)
        {
            if(!originals.ContainsKey(path))throw new NativeContractException("SourceNotFound","Only original buffers are directly editable; derived buffers are regenerated.",TraceOperationResult.NotFound);
            var buffers=originals.ToDictionary(p=>p.Key,p=>p.Value,StringComparer.Ordinal);buffers[path]=text;originals=Originals(buffers);generation=checked(generation+1);selection=null;
        }
    }
    public NativeBufferSelection Select(NativeModelSnapshot expected,string targetKind,string targetId,string instanceId,IrSource source,CancellationToken cancellationToken=default)
    {
        cancellationToken.ThrowIfCancellationRequested();lock(gate)
        {
            if(generation!=expected.Generation||descriptor.ContentHash!=expected.Descriptor.ContentHash||descriptor.CanonicalIr!=expected.Descriptor.CanonicalIr||
                originals.Count!=expected.OriginalBuffers.Count||originals.Any(p=>!expected.OriginalBuffers.TryGetValue(p.Key,out var value)||value!=p.Value))
                throw new NativeContractException("StaleBuffer","Current originals changed before actual selection.",TraceOperationResult.Stale);
            if(!expected.Buffers.TryGetValue(source.Path,out var text)||!expected.BufferSources.TryGetValue(source.Path,out var file)||file.Hash!=source.Hash||source.Start<0||source.Length<0||source.Start>text.Length||source.Length>text.Length-source.Start)
                throw new NativeContractException("StaleBuffer","Exact current original/derived span is unavailable.",TraceOperationResult.Stale);
            cancellationToken.ThrowIfCancellationRequested();selection=new(targetKind,targetId,instanceId,source.Path,source.Hash,source.Start,source.Length,text.Substring(source.Start,source.Length),generation);return selection;
        }
    }
}
