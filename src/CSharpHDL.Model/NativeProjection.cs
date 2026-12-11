using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;

namespace CSharpHDL.Model
{
    /// <summary>Pure construction of the closed, noncircular declaration projection.
    /// This helper accepts neutral draft data; it grants neither compilation nor execution authority.</summary>
    public static class NativeContractProjection
    {
        public static string Create(HardwareModel model, string bankId, CancellationToken token = default(CancellationToken))
        {
            if (model == null) throw new ArgumentNullException(nameof(model));
            token.ThrowIfCancellationRequested();
            NativeRegisterBank bank = null;
            try
            {
                var budget = new NativeAuditBudget(model, token);
                if (!IrProfile.IsM17(model.Profile) || model.RegisterMetadata == null) throw Invalid(bank);
                budget.Text(bankId?.Length ?? 0);
                foreach (var candidate in model.RegisterMetadata.Banks)
                { budget.Check(); if (candidate.Id == bankId) { if (bank != null) throw Invalid(candidate); bank = candidate; } }
                if (bank == null) throw Invalid(bank);
                return Derive(model, bank, budget);
            }
            catch (NativeBudgetException error)
            { throw new InvalidIrException(new[] { error.Finding(model, "register projection") }); }
        }

        internal static string Reconcile(HardwareModel model, NativeRegisterBank bank, string submittedJson, NativeAuditBudget budget)
        {
            budget.Check(); budget.Text(submittedJson?.Length ?? 0);
            var derived = Derive(model, bank, budget);
            // Recognition against the complete typed canonical derivation is
            // stricter than parsing an arbitrary JSON object then trusting its
            // hash: extra/missing keys, wrong kinds/order/escapes and every
            // changed fact fail this exact closed-language comparison.
            if (submittedJson == null || !string.Equals(submittedJson, derived, StringComparison.Ordinal)) throw Invalid(bank);
            budget.Text(derived.Length); // exact ASCII UTF8 hash working copy
            return IrIdentity.Hash(derived);
        }

        private static InvalidIrException Invalid(NativeRegisterBank bank)
            => new InvalidIrException(new[] { new IrFinding("InvalidRegisterProjection", "Register contract projection must exactly match its bound original declaration facts.", bank?.Id ?? "", bank?.Source) });

        private static string Derive(HardwareModel model, NativeRegisterBank bank, NativeAuditBudget budget)
        {
            if (bank == null || model.Metadata?.Configuration == null || model.RegisterMetadata == null || model.MemoryMetadata == null)
                throw Invalid(bank);
            var builder = new Projection(model, bank, budget);
            return builder.Build();
        }

        private sealed class Projection
        {
            private readonly HardwareModel model;
            private readonly NativeRegisterBank bank;
            private readonly NativeAuditBudget budget;
            private readonly Dictionary<string, IrStorage> storage = new Dictionary<string, IrStorage>(StringComparer.Ordinal);
            private readonly Dictionary<string, IrSourceFile> files = new Dictionary<string, IrSourceFile>(StringComparer.Ordinal);
            private readonly Dictionary<string, StructuredElementOrigin> origins = new Dictionary<string, StructuredElementOrigin>(StringComparer.Ordinal);
            private readonly Dictionary<string, StructuredBinding> scalar = new Dictionary<string, StructuredBinding>(StringComparer.Ordinal);
            private readonly Dictionary<string, MemoryDepthBinding> depths = new Dictionary<string, MemoryDepthBinding>(StringComparer.Ordinal);
            private readonly HashSet<string> generated = new HashSet<string>(StringComparer.Ordinal);
            private readonly SortedDictionary<string, object> parameters = new SortedDictionary<string, object>(StringComparer.Ordinal);
            internal Projection(HardwareModel model, NativeRegisterBank bank, NativeAuditBudget budget)
            { this.model = model; this.bank = bank; this.budget = budget; }
            private void Need(bool value) { budget.Check(); if (!value) throw Invalid(bank); }
            private SortedDictionary<string, object> Object(params object[] pairs)
            {
                budget.Check(pairs.Length / 2 + 1);
                var result = new SortedDictionary<string, object>(StringComparer.Ordinal);
                for (int i = 0; i < pairs.Length; i += 2) result.Add((string)pairs[i], pairs[i + 1]);
                return result;
            }
            private void Add<T>(Dictionary<string, T> dictionary, string key, T value)
            {
                budget.Check(); budget.Text(key?.Length ?? 0);
                Need(key != null && !dictionary.ContainsKey(key)); dictionary.Add(key, value);
            }
            private void Index()
            {
                foreach (var item in model.Storage) Add(storage, item.Id, item);
                foreach (var file in model.Sources) Add(files, file.Path, file);
                Need(model.Metadata.Origins != null);
                foreach (var origin in model.Metadata.Origins.Elements) Add(origins, origin.ElementId, origin);
                foreach (var binding in model.Metadata.Configuration.Bindings) Add(scalar, binding.Id, binding);
                foreach (var depth in model.MemoryMetadata.DepthBindings) Add(depths, depth.Id, depth);
                foreach (var artifact in model.RegisterMetadata.Artifacts)
                { budget.Check(); budget.Text(artifact.RelativePath?.Length ?? 0); Need(artifact.RelativePath != null); generated.Add(artifact.RelativePath); }
            }
            private object Source(IrSource source)
            {
                Need(source != null && source.Path != null && source.Hash != null && source.Declaration != null);
                budget.Text(source.Path.Length + (long)source.Hash.Length + source.Declaration.Length);
                Need(!generated.Contains(source.Path) && files.TryGetValue(source.Path, out var file) &&
                    file.Hash == source.Hash && source.Start >= 0 && source.Length > 0 && source.Start <= file.Utf16Length - source.Length);
                return Object("path", source.Path, "hash", source.Hash, "start", (long)source.Start,
                    "length", (long)source.Length, "declaration", source.Declaration);
            }
            private string Endpoint(string id)
            {
                Need(id != null && storage.TryGetValue(id, out var item));
                var target = storage[id];
                Need(target.Instance == bank.Instance && target.Source != null && !generated.Contains(target.Source.Path));
                Source(target.Source); budget.Text(target.Key.Length);
                return target.Key;
            }
            private object Argument(string name, string kind, string value)
            { Need(value != null); return Object("name", name, "kind", kind, "value", value); }
            private void EndpointArgument(List<object> arguments, SortedDictionary<string, object> endpoints, string role, string id)
            {
                if (id == null) return;
                string declaration = Endpoint(id); budget.Check(2);
                arguments.Add(Argument(role, "Endpoint", declaration)); endpoints.Add(role, declaration);
            }
            private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
            private uint Reset(string bits)
            {
                Need(bits != null && bits.Length == 32);
                uint value = 0;
                foreach (char bit in bits) { Need(bit == '0' || bit == '1'); value = (value << 1) | (uint)(bit - '0'); }
                return value;
            }
            private List<object> SortArguments(List<object> arguments)
            {
                budget.Check(arguments.Count);
                return arguments.OrderBy(a => (string)((SortedDictionary<string, object>)a)["name"], StringComparer.Ordinal).ToList();
            }
            private object Declaration(IrElement element, List<object> arguments)
            {
                Need(element.Source != null && element.Source.Declaration == element.Key);
                Need(origins.TryGetValue(element.Id, out var origin));
                var dependencies = new SortedSet<string>(StringComparer.Ordinal);
                var active = new HashSet<string>(StringComparer.Ordinal);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (string id in origin.BindingIds) Dependency(id, dependencies, active, seen, 0);
                budget.Check(dependencies.Count + 1);
                return Object("declarationKey", element.Key, "source", Source(element.Source),
                    "boundArguments", SortArguments(arguments), "dependencies", dependencies.Cast<object>().ToList());
            }
            private void Dependency(string id, SortedSet<string> declarations, HashSet<string> active, HashSet<string> seen, int depth)
            {
                Need(depth <= 128 && id != null);
                if (seen.Contains(id)) return;
                Need(active.Add(id));
                string key, kind, value; IEnumerable<string> next; IrSource source;
                if (scalar.TryGetValue(id, out var binding))
                { key = binding.DeclarationKey; kind = binding.Kind.ToString(); value = binding.Value; next = binding.Dependencies; source = binding.Source; }
                else if (depths.TryGetValue(id, out var boundDepth))
                { key = boundDepth.Key; kind = "Depth"; value = Number(boundDepth.Depth); next = boundDepth.Dependencies; source = boundDepth.Source; }
                else throw Invalid(bank);
                Need(key != null && value != null && (source == null || !generated.Contains(source.Path)));
                budget.Text(key.Length + (long)kind.Length + value.Length); budget.Check(); declarations.Add(key);
                var parameter = Object("declarationKey", key, "kind", kind, "value", value);
                if (parameters.TryGetValue(key, out var previous))
                {
                    var p = (SortedDictionary<string, object>)previous;
                    Need((string)p["kind"] == kind && (string)p["value"] == value);
                }
                else { budget.Check(); parameters.Add(key, parameter); }
                foreach (string dependency in next) Dependency(dependency, declarations, active, seen, depth + 1);
                active.Remove(id); budget.Check(); seen.Add(id);
            }
            internal string Build()
            {
                Index();
                var sourceRows = new List<object>();
                var bankArguments = new List<object> { Argument("BusProfile", "String", bank.BusProfile),
                    Argument("Clock", "Endpoint", Endpoint(bank.ClockId)), Argument("Reset", "Endpoint", Endpoint(bank.ResetId)) };
                var bankEndpoints = new SortedDictionary<string, object>(StringComparer.Ordinal);
                EndpointArgument(bankArguments, bankEndpoints, "RequestValid", bank.RequestValidId);
                EndpointArgument(bankArguments, bankEndpoints, "RequestReady", bank.RequestReadyId);
                EndpointArgument(bankArguments, bankEndpoints, "RequestWrite", bank.RequestWriteId);
                EndpointArgument(bankArguments, bankEndpoints, "Address", bank.AddressId);
                EndpointArgument(bankArguments, bankEndpoints, "WriteData", bank.WriteDataId);
                EndpointArgument(bankArguments, bankEndpoints, "WriteStrobes", bank.WriteStrobesId);
                EndpointArgument(bankArguments, bankEndpoints, "ResponseValid", bank.ResponseValidId);
                EndpointArgument(bankArguments, bankEndpoints, "ResponseReady", bank.ResponseReadyId);
                EndpointArgument(bankArguments, bankEndpoints, "ReadData", bank.ReadDataId);
                EndpointArgument(bankArguments, bankEndpoints, "Error", bank.ErrorId);
                Need(bankEndpoints.Count == 10); budget.Check(); sourceRows.Add(Declaration(bank, bankArguments));
                var words = new List<NativeRegisterWord>();
                foreach (var candidate in model.RegisterMetadata.Words)
                {
                    budget.Check();
                    if (candidate.BankId == bank.Id && !candidate.ContractWordIndex.HasValue) { budget.Check(); words.Add(candidate); }
                }
                Need(words.Count <= NativeRegisterBank.WordCapacity(bank.BusProfile) - NativeRegisterBank.ContractWords);
                budget.Check(words.Count);
                words = words.OrderBy(w => w.ByteOffset).ThenBy(w => w.Key, StringComparer.Ordinal).ToList();
                var projectedWords = new List<object>();
                foreach (var word in words)
                {
                    var arguments = new List<object> {
                        Argument("ByteOffset", "Integer", Number(word.ByteOffset)), Argument("Width", "Integer", Number(word.Width)),
                        Argument("Access", "Enum", word.Access.ToString()), Argument("Reset", "Integer", Number(Reset(word.ResetBits))),
                        Argument("WriteMask", "Integer", Number(word.WriteMask)), Argument("Maximum", "Integer", Number(word.Maximum)) };
                    var endpoints = new SortedDictionary<string, object>(StringComparer.Ordinal);
                    EndpointArgument(arguments, endpoints, "Value", word.ValueId);
                    EndpointArgument(arguments, endpoints, "HardwareSet", word.HardwareSetId);
                    EndpointArgument(arguments, endpoints, "ReadData", word.ReadDataId);
                    EndpointArgument(arguments, endpoints, "ReadValid", word.ReadValidId);
                    EndpointArgument(arguments, endpoints, "ReadPop", word.ReadPopId);
                    EndpointArgument(arguments, endpoints, "WriteReady", word.WriteReadyId);
                    EndpointArgument(arguments, endpoints, "WritePush", word.WritePushId);
                    EndpointArgument(arguments, endpoints, "WriteData", word.WriteDataId);
                    budget.Check(2); sourceRows.Add(Declaration(word, arguments));
                    projectedWords.Add(Object("declarationKey", word.Key, "byteOffset", (long)word.ByteOffset,
                        "width", (long)word.Width, "access", word.Access.ToString(), "resetBits", word.ResetBits,
                        "writeMask", (long)word.WriteMask, "maximum", (long)word.Maximum, "endpoints", endpoints));
                }
                budget.Check(sourceRows.Count + parameters.Count);
                bool wide = bank.BusProfile == NativeRegisterBank.WideBusVersion;
                var projection = Object("schema", wide ? "chdl.native.register-contract-projection.v2" : "chdl.native.register-contract-projection.v1", "nativeProfile", "m17-v1",
                    "profileContractHash", IrProfile.M17ContractDigest, "busProfile", bank.BusProfile,
                    "closedBankDeclarationKey", bank.Key, "instancePath", bank.Instance,
                    "originalSourceDeclarations", sourceRows.OrderBy(s => (string)((SortedDictionary<string, object>)s)["declarationKey"], StringComparer.Ordinal).ToList(),
                    "resolvedParameters", parameters.Values.ToList(), "words", projectedWords,
                    "contractIdPlacement", Object("firstOffset", 0L, "words", 8L, "wordBits", 32L, "encoding", NativeRegisterContract.WordEncoding));
                if (wide) projection.Add("addressBits", (long)bank.AddressBits);
                var text = new StringBuilder(); Write(projection, text, 0); budget.Text(text.Length); return text.ToString();
            }
            private void Append(StringBuilder output, string text) { budget.Text(text.Length); output.Append(text); }
            private void Write(object value, StringBuilder output, int depth)
            {
                Need(depth <= 32);
                if (value is string text) { Quote(text, output); return; }
                if (value is long number) { Append(output, Number(number)); return; }
                if (value is SortedDictionary<string, object> map)
                {
                    Append(output, "{"); bool comma = false;
                    foreach (var pair in map)
                    { if (comma) Append(output, ","); comma = true; Quote(pair.Key, output); Append(output, ":"); Write(pair.Value, output, depth + 1); }
                    Append(output, "}"); return;
                }
                if (value is List<object> list)
                {
                    Append(output, "["); bool comma = false;
                    foreach (var item in list) { if (comma) Append(output, ","); comma = true; Write(item, output, depth + 1); }
                    Append(output, "]"); return;
                }
                throw Invalid(bank);
            }
            private void Quote(string value, StringBuilder output)
            {
                budget.Text(value.Length);
                try { new UTF8Encoding(false, true).GetByteCount(value); }
                catch (EncoderFallbackException) { throw Invalid(bank); }
                Append(output, "\"");
                foreach (char c in value)
                {
                    switch (c)
                    {
                        case '"': Append(output, "\\\""); break; case '\\': Append(output, "\\\\"); break;
                        case '\b': Append(output, "\\b"); break; case '\f': Append(output, "\\f"); break;
                        case '\n': Append(output, "\\n"); break; case '\r': Append(output, "\\r"); break;
                        case '\t': Append(output, "\\t"); break;
                        default:
                            if (c < ' ' || c > '~') Append(output, "\\u" + ((int)c).ToString("x4", CultureInfo.InvariantCulture));
                            else { budget.Text(1); output.Append(c); }
                            break;
                    }
                }
                Append(output, "\"");
            }
        }
    }
}
