using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using CSharpHDL.Compiler;
using CSharpHDL.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace CSharpHDL.Generators
{
    [Generator(LanguageNames.CSharp)]
    public sealed class HardwareGenerator : IIncrementalGenerator
    {
        public const string FrontendVersion = "m02-frontend-v1";
        public const string StructuredFrontendVersion = "m15-frontend-v1";
        public const string MemoryFrontendVersion = "m16-frontend-v1";
        public const string M17FrontendVersion = "m17-frontend-v1";
        public const string M30FrontendVersion = "m30-frontend-v1";
        public const string ResolvedLogicFrontendVersion = "m31-frontend-v1";
        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            // A compilable empty API breaks the dependency cycle between consumer code and generated models.
            // It contains no model data; the optional implementation is emitted only after full verification.
            context.RegisterPostInitializationOutput(output => output.AddSource("ModelCatalog.Api.g.cs", CatalogApi));
            var options = context.AnalyzerConfigOptionsProvider.Select((provider, token) =>
            {
                provider.GlobalOptions.TryGetValue("build_property.CSharpHdlSourceRoot", out var root);
                provider.GlobalOptions.TryGetValue("build_property.CSharpHdlProfile", out var profile);
                provider.GlobalOptions.TryGetValue("build_property.CSharpHdlCaptureProjectInputs", out var capture);
                return new Options(root, string.IsNullOrEmpty(profile) ? IrProfile.Current.Id : profile,
                    string.Equals(capture, "true", StringComparison.OrdinalIgnoreCase));
            }).WithTrackingName("HardwareOptions");
            var inputs = context.CompilationProvider.Combine(options);
            var analysis = inputs.Select((input, token) => Analyze((CSharpCompilation)input.Left, input.Right, token))
                .WithTrackingName("HardwareAnalysis");
            var sources = analysis.SelectMany((value, token) => value.Sources).WithTrackingName("HardwareDescriptorSources");
            context.RegisterSourceOutput(sources, (output, value) => output.AddSource(value.Hint, value.Text));
            context.RegisterSourceOutput(analysis.Combine(inputs), (output, input) =>
            {
                foreach (var diagnostic in HardwareDiagnostics.Create(input.Right.Left, input.Left.Findings, input.Right.Right.Root, output.CancellationToken))
                    output.ReportDiagnostic(diagnostic);
            });
        }

        private static Analysis Analyze(CSharpCompilation compilation, Options options, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (options.Profile != IrProfile.Current.Id && options.Profile != IrProfile.M15.Id && options.Profile != IrProfile.M16.Id && options.Profile != IrProfile.M17.Id && options.Profile != IrProfile.M30.Id && options.Profile != IrProfile.M31.Id && options.Profile != IrProfile.AsyncRegisterReset.Id && options.Profile != IrProfile.FixedPoint.Id)
                return new Analysis(ImmutableArray<Source>.Empty, ImmutableArray.Create(new FrontendFinding("UnsupportedProfile", "Requested hardware profile is not supported.", null, ruleId: "M01-BND-HOST")));
            var result = CompilationFrontend.Analyze(compilation, ElaborationOptions.ForProject(options.Root, options.Profile), token);
            if (!result.Success) return new Analysis(ImmutableArray<Source>.Empty, result.Findings.ToImmutableArray());
            var sources = ImmutableArray.CreateBuilder<Source>(); var registrations = new System.Text.StringBuilder();
            try
            {
                foreach (var generated in result.GeneratedSources.Where(s => s.Role == "Decoder" || s.Role == "Host"))
                {
                    token.ThrowIfCancellationRequested();
                    sources.Add(new Source(generated.RelativePath, generated.Text));
                }
                foreach (var model in result.Models)
                {
                    token.ThrowIfCancellationRequested();
                    if (model.Model.Profile.Id != options.Profile)
                        return new Analysis(ImmutableArray<Source>.Empty, ImmutableArray.Create(new FrontendFinding("UnsupportedProfile", "Frontend output does not match the explicitly selected profile.", model.Model.Instances.FirstOrDefault()?.Source, ruleId: "M01-BND-HOST")));
                    string xml = CanonicalIr.Serialize(model.Model, token), hash = IrIdentity.Hash(xml), id = IrIdentity.Hash(model.Name);
                    string frontend = options.Profile == IrProfile.FixedPoint.Id ? IrProfile.FixedPointFrontend : options.Profile == IrProfile.AsyncRegisterReset.Id ? IrProfile.AsyncRegisterResetFrontend :
                        options.Profile == IrProfile.M31.Id ? ResolvedLogicFrontendVersion : options.Profile == IrProfile.M30.Id ? M30FrontendVersion : options.Profile == IrProfile.M17.Id ? M17FrontendVersion : options.Profile == IrProfile.M16.Id ? MemoryFrontendVersion : options.Profile == IrProfile.M15.Id ? StructuredFrontendVersion : FrontendVersion;
                    string field = "Descriptor_" + id;
                    // UTF-8 literals use static data in the consumer assembly. The catalog
                    // can exceed the aggregate user-string heap even when each model fits.
                    string payload = "global::System.Text.Encoding.UTF8.GetString(" + Literal(xml) + "u8)";
                    string receipt = options.CaptureProjectInputs
                        ? "[assembly: global::System.Reflection.AssemblyMetadataAttribute(" + Literal("CSharpHDL.Project.Model." + model.Name) + ", " + Literal(hash) + ")]\n"
                        : "";
                    string text = "// <auto-generated/>\n" + receipt + "namespace CSharpHDL.Generated { internal static partial class ModelCatalog { private static readonly global::CSharpHDL.ModelDescriptor " + field +
                        " = new global::CSharpHDL.ModelDescriptor(" + Literal(model.Name) + ", " + payload + ", " + Literal(hash) + ", " + Literal(frontend) + "); } }\n";
                    sources.Add(new Source("Model_" + id + ".g.cs", text));
                    registrations.Append("models.Add(").Append(field).Append(");\n");
                }
                if (sources.Count > 0) sources.Add(new Source("ModelCatalog.Registration.g.cs", "// <auto-generated/>\nnamespace CSharpHDL.Generated { internal static partial class ModelCatalog { static partial void Populate(global::System.Collections.Generic.List<global::CSharpHDL.ModelDescriptor> models) {\n" + registrations + "} } }\n"));
            }
            catch (OperationCanceledException) { throw; }
            catch (InvalidIrException error)
            {
                return new Analysis(ImmutableArray<Source>.Empty, error.Findings.Select(f => new FrontendFinding(f.Code, f.Message, f.Source, ruleId: "M01-BND-HOST")).ToImmutableArray());
            }
            catch (Exception error)
            {
                return new Analysis(ImmutableArray<Source>.Empty, ImmutableArray.Create(new FrontendFinding("InternalFailure", "Descriptor encoding failed (" + error.GetType().Name + "); no model was published.", null, ruleId: "M01-BND-HOST")));
            }
            token.ThrowIfCancellationRequested();
            return new Analysis(sources.ToImmutable(), ImmutableArray<FrontendFinding>.Empty);
        }
        private static string Literal(string text) => SymbolDisplay.FormatLiteral(text, true);

        private const string CatalogApi = "// <auto-generated/>\nnamespace CSharpHDL.Generated { internal static partial class ModelCatalog {\n" +
            "internal static global::System.Collections.Generic.IReadOnlyList<global::CSharpHDL.ModelDescriptor> All { get { return Create(); } }\n" +
            "private static global::System.Collections.Generic.IReadOnlyList<global::CSharpHDL.ModelDescriptor> Create() { var models = new global::System.Collections.Generic.List<global::CSharpHDL.ModelDescriptor>(); Populate(models); return models.AsReadOnly(); }\n" +
            "static partial void Populate(global::System.Collections.Generic.List<global::CSharpHDL.ModelDescriptor> models);\n} }\n";

        private sealed class Options : IEquatable<Options>
        {
            internal Options(string root, string profile, bool captureProjectInputs) { Root = root; Profile = profile; CaptureProjectInputs = captureProjectInputs; }
            internal string Root { get; }
            internal string Profile { get; }
            internal bool CaptureProjectInputs { get; }
            public bool Equals(Options other) => other != null && Root == other.Root && Profile == other.Profile && CaptureProjectInputs == other.CaptureProjectInputs;
            public override bool Equals(object other) => Equals(other as Options);
            public override int GetHashCode() => ((Root?.GetHashCode() ?? 0) * 397 ^ Profile.GetHashCode()) * 397 ^ CaptureProjectInputs.GetHashCode();
        }
        private sealed class Source : IEquatable<Source>
        {
            internal Source(string hint, string text) { Hint = hint; Text = text; }
            internal string Hint { get; }
            internal string Text { get; }
            public bool Equals(Source other) => other != null && Hint == other.Hint && Text == other.Text;
            public override bool Equals(object other) => Equals(other as Source);
            public override int GetHashCode() => Hint.GetHashCode() * 397 ^ Text.GetHashCode();
        }
        private sealed class Analysis : IEquatable<Analysis>
        {
            internal Analysis(ImmutableArray<Source> sources, ImmutableArray<FrontendFinding> findings)
            {
                Sources = sources; Findings = findings;
                Key = Number(findings.Length) + ";" + string.Join("", findings.Select(f => Part(f.Code) + Part(f.Message) + Part(f.RuleId) + Part(f.CompilerDiagnostic) + Site(f.Source) + Number(f.AdditionalSources.Count) + ";" + string.Join("", f.AdditionalSources.Select(Site))));
            }
            internal ImmutableArray<Source> Sources { get; }
            internal ImmutableArray<FrontendFinding> Findings { get; }
            private string Key { get; }
            private static string Number(int value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            private static string Part(string value) => value == null ? "-1:" : Number(value.Length) + ":" + value;
            private static string Site(IrSource source) => source == null ? "none;" : Part(source.Path) + Part(source.Hash) + Number(source.Start) + ":" + Number(source.Length) + ";" + Part(source.Declaration);
            public bool Equals(Analysis other) => other != null && Key == other.Key && Sources.SequenceEqual(other.Sources);
            public override bool Equals(object other) => Equals(other as Analysis);
            public override int GetHashCode() => Key.GetHashCode() ^ Sources.Length;
        }
    }
}
