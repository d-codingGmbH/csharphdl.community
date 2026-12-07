using System.Diagnostics;
using System.Text.Json;

namespace CSharpHDL.Eda;

public static partial class MemorySynthesisVerification
{
    /// <summary>Finds a conclusive violation of the unchanged 512-cell goal in
    /// an actual mapped JSON prefix. Only complete distinct cell objects under
    /// modules.chdl_m16_memory.cells count. A result is negative data evidence,
    /// never a positive mapping or owned-producer receipt. A suffix after the
    /// 513th complete cell is intentionally not consumed or qualified.</summary>
    public static int? FirstResourceViolation(Stream mapped, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mapped); cancellationToken.ThrowIfCancellationRequested();
        if (!mapped.CanRead) throw new ArgumentException("A readable retained mapped-output stream is required.", nameof(mapped));
        const int maximumBytes = 67108864;
        byte[] buffer = new byte[65536]; int retained = 0, total = 0; bool final = false;
        var state = new JsonReaderState(new JsonReaderOptions { MaxDepth = 64 });
        var counter = new ResourcePrefixCounter(cancellationToken);
        while (true)
        {
            counter.Check();
            if (!final && retained < buffer.Length)
            {
                int room = Math.Min(buffer.Length - retained, maximumBytes - total);
                if (room == 0)
                {
                    // A seekable retained file exposes EOF without another
                    // allocation. For other streams one byte distinguishes
                    // exact-bound EOF from an oversized envelope.
                    bool eof = mapped.CanSeek ? mapped.Position == mapped.Length : mapped.ReadByte() == -1;
                    counter.Check();
                    if (!eof) throw new InvalidDataException("Mapped resource prefix exceeds its 64 MiB input bound.");
                    final = true;
                }
                if (final) continue;
                int read = mapped.Read(buffer, retained, room); counter.Check();
                if (read == 0) final = true; else { retained += read; total += read; }
            }
            var reader = new Utf8JsonReader(buffer.AsSpan(0, retained), final, state);
            while (reader.Read()) if (counter.Consume(ref reader)) return 513;
            int consumed = checked((int)reader.BytesConsumed); state = reader.CurrentState;
            retained -= consumed;
            if (retained != 0) buffer.AsSpan(consumed, retained).CopyTo(buffer);
            if (final) { counter.Complete(); return null; }
            if (retained == buffer.Length) throw new InvalidDataException("Mapped resource prefix contains a token larger than its 64 KiB reader bound.");
        }
    }

    private sealed class ResourcePrefixCounter(CancellationToken token)
    {
        private enum Kind { Root, Modules, Top, Cells, Cell, Other }
        private sealed class Frame(Kind kind, bool array)
        {
            internal readonly Kind Kind = kind;
            internal readonly bool Array = array;
            internal readonly HashSet<string> Properties = new(StringComparer.Ordinal);
            internal string? Property;
            internal int RequiredFields, Characters;
        }
        private readonly Stopwatch timer = Stopwatch.StartNew();
        private readonly Stack<Frame> frames = new();
        private int cells, retainedCharacters, retainedKeys, work;
        private bool started, ended;
        internal void Check()
        {
            token.ThrowIfCancellationRequested();
            if (++work > 8000000 || timer.ElapsedMilliseconds > 5000) throw new InvalidDataException("Mapped resource prefix exceeds its finite work/time bound.");
        }
        private static void Shape(bool condition)
        { if (!condition) throw new JsonException("Malformed mapped resource prefix; no resource violation is established."); }
        internal bool Consume(ref Utf8JsonReader reader)
        {
            Check();
            if (reader.TokenType == JsonTokenType.PropertyName)
            {
                Shape(frames.Count != 0 && !frames.Peek().Array && reader.ValueSpan.Length <= 4096);
                string name = reader.GetString()!; var parent = frames.Peek();
                if (retainedKeys >= 100000 || name.Length > 4194304 - retainedCharacters) throw new InvalidDataException("Mapped resource prefix exceeds its finite key bound.");
                Shape(parent.Property is null && parent.Properties.Add(name));
                retainedKeys++; retainedCharacters += name.Length; parent.Characters += name.Length; parent.Property = name;
                return false;
            }
            if (reader.TokenType is JsonTokenType.EndObject or JsonTokenType.EndArray)
            {
                Shape(frames.Count != 0); var endedFrame = frames.Pop();
                Shape(endedFrame.Property is null && endedFrame.Array == (reader.TokenType == JsonTokenType.EndArray));
                retainedKeys -= endedFrame.Properties.Count; retainedCharacters -= endedFrame.Characters;
                if (endedFrame.Kind == Kind.Cell)
                {
                    Shape(endedFrame.RequiredFields == 7);
                    if (++cells == 513) return true;
                }
                if (frames.Count == 0) ended = true;
                return false;
            }
            if (frames.Count == 0)
            {
                Shape(!started && reader.TokenType == JsonTokenType.StartObject); started = true;
                frames.Push(new(Kind.Root, false)); return false;
            }
            var frame = frames.Peek(); string? property = frame.Property;
            Shape(frame.Array || property is not null); frame.Property = null;
            Kind kind = Kind.Other;
            if (!frame.Array)
            {
                if (frame.Kind == Kind.Root && property == "modules") kind = Kind.Modules;
                else if (frame.Kind == Kind.Modules && property == "chdl_m16_memory") kind = Kind.Top;
                else if (frame.Kind == Kind.Top && property == "cells") kind = Kind.Cells;
                else if (frame.Kind == Kind.Cells) kind = Kind.Cell;
                if (kind != Kind.Other) Shape(reader.TokenType == JsonTokenType.StartObject);
                if (frame.Kind == Kind.Cell)
                {
                    if (property == "type") { Shape(reader.TokenType == JsonTokenType.String && reader.ValueSpan.Length is > 0 and <= 4096 && !string.IsNullOrEmpty(reader.GetString())); frame.RequiredFields |= 1; }
                    else if (property == "parameters") { Shape(reader.TokenType == JsonTokenType.StartObject); frame.RequiredFields |= 2; }
                    else if (property == "connections") { Shape(reader.TokenType == JsonTokenType.StartObject); frame.RequiredFields |= 4; }
                }
            }
            if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                frames.Push(new(kind, reader.TokenType == JsonTokenType.StartArray));
            return false;
        }
        internal void Complete() { Check(); Shape(started && ended && frames.Count == 0); }
    }
}
