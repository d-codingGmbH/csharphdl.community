using System.Threading;
using CSharpHDL.Model;
using Microsoft.CodeAnalysis;

namespace CSharpHDL.Compiler
{
    /// <summary>Small shared operation that exercises private dependency loading and cancellation.</summary>
    public static class CompilationInspector
    {
        public static CompilationSummary Inspect(Compilation compilation, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = 0;
            foreach (var tree in compilation.SyntaxTrees)
            {
                cancellationToken.ThrowIfCancellationRequested();
                count++;
            }
            return new CompilationSummary(count, typeof(DescriptionOnlyException).FullName);
        }
    }
}
