using System;
using System.Collections.Generic;
using System.Linq;

namespace CSharpHDL.Model
{
    /// <summary>
    /// Immutable compiler facts for declared types, aggregates and expansion.
    /// This is construction input, not a verified model or a new wire shape.
    /// </summary>
    public sealed class StructuredDeclaredCatalog
    {
        public StructuredDeclaredCatalog(IEnumerable<StructuredTypeDefinition> types = null, IEnumerable<StructuredAggregate> aggregates = null,
            StructuredOrigins origins = null, IEnumerable<StructuredConstructEvaluation> evaluations = null,
            IEnumerable<StructuredStreamMetadata> streams = null, IEnumerable<StructuredLatencyMetadata> latencies = null,
            IEnumerable<StructuredResourceMetadata> resources = null, IEnumerable<StructuredBinding> bindings = null)
        {
            Types = StructuredData.Copy(types); Aggregates = StructuredData.Copy(aggregates);
            Origins = origins ?? new StructuredOrigins(); Evaluations = StructuredData.Copy(evaluations);
            Streams = StructuredData.Copy(streams); Latencies = StructuredData.Copy(latencies);
            Resources = StructuredData.Copy(resources); Bindings = StructuredData.Copy(bindings);
        }
        public IReadOnlyList<StructuredTypeDefinition> Types { get; }
        public IReadOnlyList<StructuredAggregate> Aggregates { get; }
        public StructuredOrigins Origins { get; }
        public IReadOnlyList<StructuredConstructEvaluation> Evaluations { get; }
        public IReadOnlyList<StructuredStreamMetadata> Streams { get; }
        public IReadOnlyList<StructuredLatencyMetadata> Latencies { get; }
        public IReadOnlyList<StructuredResourceMetadata> Resources { get; }
        public IReadOnlyList<StructuredBinding> Bindings { get; }

        /// <summary>Combines distinct producers without concealing duplicate or conflicting facts.</summary>
        public static StructuredDeclaredCatalog Merge(params StructuredDeclaredCatalog[] catalogs)
        {
            var sources = StructuredData.Copy(catalogs == null ? null : catalogs.Where(c => c != null));
            return new StructuredDeclaredCatalog(sources.SelectMany(c => c.Types), sources.SelectMany(c => c.Aggregates),
                new StructuredOrigins(sources.SelectMany(c => c.Origins.Constructs), sources.SelectMany(c => c.Origins.Contexts), sources.SelectMany(c => c.Origins.Elements)),
                sources.SelectMany(c => c.Evaluations), sources.SelectMany(c => c.Streams), sources.SelectMany(c => c.Latencies),
                sources.SelectMany(c => c.Resources), sources.SelectMany(c => c.Bindings));
        }
    }
}
