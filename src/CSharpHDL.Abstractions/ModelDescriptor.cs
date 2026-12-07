using System;

namespace CSharpHDL
{
    /// <summary>Generated immutable data envelope. Decode its IR through the verifier before execution.</summary>
    public sealed class ModelDescriptor
    {
        public ModelDescriptor(string name, string canonicalIr, string contentHash, string frontendVersion)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
            CanonicalIr = canonicalIr ?? throw new ArgumentNullException(nameof(canonicalIr));
            ContentHash = contentHash ?? throw new ArgumentNullException(nameof(contentHash));
            FrontendVersion = frontendVersion ?? throw new ArgumentNullException(nameof(frontendVersion));
        }
        public string Name { get; }
        public string CanonicalIr { get; }
        public string ContentHash { get; }
        public string FrontendVersion { get; }
    }
}
