using System;
using System.Collections.Generic;
using System.Linq;
using CSharpHDL.Model;

namespace CSharpHDL.Compiler
{
    public sealed class ElaboratedValueLeaf
    {
        public ElaboratedValueLeaf(string memberPath, string typeId, IrType type, int high, int low, IrSource source = null)
        { MemberPath = memberPath; TypeId = typeId; Type = type; High = high; Low = low; Source = source; }
        public string MemberPath { get; }
        public string TypeId { get; }
        public IrType Type { get; }
        public int High { get; }
        public int Low { get; }
        public IrSource Source { get; }
    }
    public sealed class ElaboratedValueShape
    {
        public ElaboratedValueShape(StructuredTypeDefinition definition, IEnumerable<ElaboratedValueLeaf> leaves)
        { Definition = definition; Leaves = Array.AsReadOnly(leaves.ToArray()); }
        public string TypeId => Definition.Id;
        public string DeclarationKey => Definition.DeclarationKey;
        public IrType PackedType => Definition.Type;
        public StructuredTypeDefinition Definition { get; }
        public IReadOnlyList<ElaboratedValueLeaf> Leaves { get; }
    }
    public sealed class ElaboratedStorageLeaf
    {
        public ElaboratedStorageLeaf(string memberPath, IrStorage storage, string typeId)
        { MemberPath = memberPath; Storage = storage; TypeId = typeId; }
        public string MemberPath { get; }
        public IrStorage Storage { get; }
        public string TypeId { get; }
    }
    public sealed class ElaboratedStorageValue
    {
        public ElaboratedStorageValue(string instance, string declarationKey, int? index, string typeId, IrSource source,
            IEnumerable<ElaboratedStorageLeaf> leaves)
        { Instance = instance; DeclarationKey = declarationKey; Index = index; TypeId = typeId; Source = source; Leaves = Array.AsReadOnly(leaves.ToArray()); }
        public string Instance { get; }
        public string DeclarationKey { get; }
        public int? Index { get; }
        public string TypeId { get; }
        public IrSource Source { get; }
        public IReadOnlyList<ElaboratedStorageLeaf> Leaves { get; }
    }
    public sealed class ElaboratedStorageArray
    {
        public ElaboratedStorageArray(string instance, string declarationKey, int length, string typeId, IrSource source)
        { Instance = instance; DeclarationKey = declarationKey; Length = length; TypeId = typeId; Source = source; }
        public string Instance { get; }
        public string DeclarationKey { get; }
        public int Length { get; }
        public string TypeId { get; }
        public IrSource Source { get; }
    }
}
