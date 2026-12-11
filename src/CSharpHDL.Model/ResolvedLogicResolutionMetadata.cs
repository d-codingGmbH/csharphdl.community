using System;
using System.Collections.Generic;
using System.Linq;

namespace CSharpHDL.Model
{
    /// <summary>Fixed membership references; actual type/source/initial values belong to storage.</summary>
    public sealed class ResolvedLogicResolvedNet
    {
        public ResolvedLogicResolvedNet(string storageId, IEnumerable<string> driverIds = null)
            : this(storageId, driverIds, false) { }
        public ResolvedLogicResolvedNet(string storageId, IEnumerable<string> driverIds, bool large)
        {
            ResolvedLogicTypes.RequireId(storageId); StorageId = storageId;
            DriverIds = Copy(driverIds, large ? ResolvedLogicModelMetadata.LargeSlotsPerNet : ResolvedLogicModelMetadata.ReferenceSlotsPerNet);
            foreach (var id in DriverIds) ResolvedLogicTypes.RequireId(id);
        }
        public string StorageId { get; }
        public IReadOnlyList<string> DriverIds { get; }
        private static IReadOnlyList<string> Copy(IEnumerable<string> values, int cap)
        {
            var copy = (values ?? Enumerable.Empty<string>()).Take(cap + 1).ToArray();
            if (copy.Length > cap || copy.Any(value => value == null)) throw new ArgumentException("Bounded nonnull fixed driver membership required.");
            return Array.AsReadOnly(copy);
        }
    }
    public sealed class ResolvedLogicDriver
    {
        public ResolvedLogicDriver(string storageId, string netStorageId, string ownerProcessId)
        { ResolvedLogicTypes.RequireId(storageId); ResolvedLogicTypes.RequireId(netStorageId); ResolvedLogicTypes.RequireId(ownerProcessId); StorageId = storageId; NetStorageId = netStorageId; OwnerProcessId = ownerProcessId; }
        public string StorageId { get; }
        public string NetStorageId { get; }
        public string OwnerProcessId { get; }
    }
    public sealed class ResolvedLogicModelMetadata
    {
        public const string Version = "chdl.native.resolution.v1";
        public const string LargeVersion = "chdl.native.resolution.v2";
        public const string BoundariesVersion = "chdl.native.boundaries.v1";
        public const string LargeBoundariesVersion = "chdl.native.boundaries.v2";
        public const int ReferenceNets = 32, ReferenceDrivers = 128, ReferenceSlotsPerNet = 4, ReferenceBoundaries = 128;
        public const int LargeNets = 1024, LargeDrivers = 4096, LargeSlotsPerNet = 32, LargeBoundaries = 4096;
        public ResolvedLogicModelMetadata(IEnumerable<ResolvedLogicResolvedNet> nets = null, IEnumerable<ResolvedLogicDriver> drivers = null)
            : this(nets, drivers, null) { }
        public ResolvedLogicModelMetadata(IEnumerable<ResolvedLogicResolvedNet> nets, IEnumerable<ResolvedLogicDriver> drivers, IEnumerable<ResolvedLogicBoundary> boundaries)
            : this(nets, drivers, boundaries, false) { }
        public ResolvedLogicModelMetadata(IEnumerable<ResolvedLogicResolvedNet> nets, IEnumerable<ResolvedLogicDriver> drivers,
            IEnumerable<ResolvedLogicBoundary> boundaries, bool large)
        {
            Large = large;
            Nets = Copy(nets, large ? LargeNets : ReferenceNets);
            Drivers = Copy(drivers, large ? LargeDrivers : ReferenceDrivers);
            Boundaries = Copy(boundaries, large ? LargeBoundaries : ReferenceBoundaries);
            if (Nets.Any(n => n.DriverIds.Count > (large ? LargeSlotsPerNet : ReferenceSlotsPerNet)))
                throw new ArgumentException("Fixed membership exceeds the selected resolution catalog bounds.");
        }
        public bool Large { get; }
        public string CatalogVersion => Large ? LargeVersion : Version;
        public string BoundaryCatalogVersion => Large ? LargeBoundariesVersion : BoundariesVersion;
        public IReadOnlyList<ResolvedLogicResolvedNet> Nets { get; }
        public IReadOnlyList<ResolvedLogicDriver> Drivers { get; }
        public IReadOnlyList<ResolvedLogicBoundary> Boundaries { get; }
        public int ItemCount => Nets.Count + Drivers.Count + Nets.Sum(net => net.DriverIds.Count) + Boundaries.Count;
        private static IReadOnlyList<T> Copy<T>(IEnumerable<T> values, int cap) where T : class
        {
            var copy = (values ?? Enumerable.Empty<T>()).Take(cap + 1).ToArray();
            if (copy.Length > cap || copy.Any(value => value == null)) throw new ArgumentException("Resolution catalog exceeds its finite bounds.");
            return Array.AsReadOnly(copy);
        }
    }
    /// <summary>Closed type/alphabet facts. A valid value type alone is not profile admission.</summary>
    public static class ResolvedLogicTypes
    {
        internal static void RequireId(string id)
        { if (id == null || id.Length != 64 || id.Any(c => !(c >= '0' && c <= '9' || c >= 'a' && c <= 'f'))) throw new ArgumentException("A bounded canonical resolution reference ID is required."); }
        public static bool IsNewDomain(IrDomain domain) => domain == IrDomain.Binary2 || domain == IrDomain.StdLogic9;
        public static bool IsNewValue(IrType type) => type != null && IsNewDomain(type.Domain) && type.Width >= 1 && type.Width <= 8 && !type.Signed;
        public static bool IsLegacyType(IrType type) => type != null && type.Width >= 1 &&
            (type.Domain == IrDomain.Bits4 || (type.Domain == IrDomain.Logic4 || type.Domain == IrDomain.Predicate) && type.Width == 1 && !type.Signed);
        public static bool IsAdmittedType(IrProfile profile, IrType type) => IsLegacyType(type) || IrProfile.IsM31(profile) && IsNewValue(type);
        public static bool IsLiteral(IrType type, string bits)
        {
            if (type == null || bits == null || bits.Length != type.Width) return false;
            string alphabet = type.Domain == IrDomain.Binary2 || type.Domain == IrDomain.Predicate ? "01" : type.Domain == IrDomain.StdLogic9 ? "UX01ZWLH-" : type.Domain == IrDomain.Logic4 || type.Domain == IrDomain.Bits4 ? "01XZ" : "";
            return bits.All(value => alphabet.IndexOf(value) >= 0);
        }
    }
}
