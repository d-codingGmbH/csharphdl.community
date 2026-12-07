using System;

namespace CSharpHDL
{
    /// <summary>Hardware descriptions are compiler input, not executable simulation methods.</summary>
    public sealed class DescriptionOnlyException : InvalidOperationException
    {
        public DescriptionOnlyException() : base("CSharpHDL hardware descriptions cannot be executed as CLR code.") { }
    }
}
