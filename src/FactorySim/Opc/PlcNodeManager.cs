// Utils.LogError without a telemetry context is obsolete in 1.5.378; same reason as in PlcOpcServer.cs.
#pragma warning disable CS0618
using Opc.Ua;
using Opc.Ua.Server;
using ProvingLine.Contracts.Plc;
using StatusCodes = Opc.Ua.StatusCodes;

namespace FactorySim.Opc;

/// <summary>
/// Exposes one PlcMemory as two array nodes: ns=2;s={code}.B (Boolean[]) and ns=2;s={code}.W (UInt16[]).
/// Nothing else is exposed, so there is one source of truth for signals.
///
/// Write rule. OPC clients are the host side. A whole-array write would replace words the equipment owns, so it is rejected
/// (BadNotSupported). A client must write with an IndexRange (for example "32:36"), and every element goes through a host
/// PlcView, so writing an equipment-owned address throws and is answered with BadUserAccessDenied. A write is applied
/// all or nothing: ownership is checked for the whole range before anything changes.
/// </summary>
public sealed class PlcNodeManager : CustomNodeManager2
{
    public const string NamespaceUri = "urn:provingline:factorysim";

    /// <summary>One machine's nodes: its own memory, its own map (the host ownership rule differs per map), its own last-seen copies.</summary>
    sealed class Unit(OpcMachine machine)
    {
        public readonly OpcMachine Machine = machine;
        public readonly PlcView Host = new(machine.Memory, PlcWriter.Host, machine.Map);
        public BaseDataVariableState? Bits, Words;
        public bool[] LastBits = Array.Empty<bool>();
        public ushort[] LastWords = Array.Empty<ushort>();
    }

    readonly List<Unit> _units;
    readonly TimeSpan _refreshPeriod;
    Timer? _timer;
    readonly Action? _refreshProbe;
    long _refreshErrors;

    /// <summary>Exceptions swallowed by the refresh timer. Each one is logged; the timer keeps running.</summary>
    public long RefreshErrors => Interlocked.Read(ref _refreshErrors);

    /// <summary>One machine (the M0 stacker and most tests).</summary>
    public PlcNodeManager(IServerInternal server, ApplicationConfiguration config, PlcMemory memory, string equipmentCode,
        PlcMap? map = null, TimeSpan? refreshPeriod = null, Action? refreshProbe = null, Action<int, bool>? hostBitWritten = null)
        : this(server, config, [new OpcMachine(equipmentCode, memory, map ?? PlcMap.StackerV1, hostBitWritten)], refreshPeriod, refreshProbe) { }

    /// <summary>Every machine of a line: nodes {code}.B and {code}.W for each.</summary>
    public PlcNodeManager(IServerInternal server, ApplicationConfiguration config, IReadOnlyList<OpcMachine> machines,
        TimeSpan? refreshPeriod = null, Action? refreshProbe = null)
        : base(server, config, NamespaceUri)
    {
        _units = machines.Select(m => new Unit(m)).ToList();
        _refreshProbe = refreshProbe;
        _refreshPeriod = refreshPeriod ?? TimeSpan.FromMilliseconds(25);
        SystemContext.NodeIdFactory = this;
    }

    public override void CreateAddressSpace(IDictionary<NodeId, IList<IReference>> externalReferences)
    {
        lock (Lock)
        {
            foreach (var u in _units) CreateUnit(u, externalReferences);
            _timer = new Timer(_ => TimerTick(), null, _refreshPeriod, _refreshPeriod);
        }
    }

    void CreateUnit(Unit u, IDictionary<NodeId, IList<IReference>> externalReferences)
    {
        var code = u.Machine.Code;
        var memory = u.Machine.Memory;
        var root = new FolderState(null)
        {
            SymbolicName = code, ReferenceTypeId = ReferenceTypes.Organizes, TypeDefinitionId = ObjectTypeIds.FolderType,
            NodeId = new NodeId(code, NamespaceIndex), BrowseName = new QualifiedName(code, NamespaceIndex),
            DisplayName = code, EventNotifier = EventNotifiers.None,
        };
        root.AddReference(ReferenceTypes.Organizes, true, ObjectIds.ObjectsFolder);
        if (!externalReferences.TryGetValue(ObjectIds.ObjectsFolder, out var refs))
            externalReferences[ObjectIds.ObjectsFolder] = refs = new List<IReference>();
        refs.Add(new NodeStateReference(ReferenceTypes.Organizes, false, root.NodeId));

        u.LastBits = memory.GetBits();
        u.LastWords = memory.GetWords(0, memory.WordCount);
        u.Bits = MakeArray(root, $"{code}.B", DataTypeIds.Boolean, memory.BitCount, (bool[])u.LastBits.Clone());
        u.Words = MakeArray(root, $"{code}.W", DataTypeIds.UInt16, memory.WordCount, (ushort[])u.LastWords.Clone());
        // The SDK stores a written (partial) array as the node value after our handler returns Good.
        // Reads therefore always take the value from PlcMemory, which is the single source of truth.
        u.Bits.OnReadValue = (ISystemContext c, NodeState n, NumericRange r, QualifiedName e, ref object v, ref StatusCode st, ref DateTime t) =>
        { v = memory.GetBits(); return ServiceResult.Good; };
        u.Words.OnReadValue = (ISystemContext c, NodeState n, NumericRange r, QualifiedName e, ref object v, ref StatusCode st, ref DateTime t) =>
        { v = memory.GetWords(0, memory.WordCount); return ServiceResult.Good; };
        u.Bits.OnWriteValue = (ISystemContext ctx, NodeState node, NumericRange range, QualifiedName enc, ref object value, ref StatusCode status, ref DateTime ts)
            => OnWriteBits(u, range, value);
        u.Words.OnWriteValue = (ISystemContext ctx, NodeState node, NumericRange range, QualifiedName enc, ref object value, ref StatusCode status, ref DateTime ts)
            => OnWriteWords(u, range, value);
        AddPredefinedNode(SystemContext, root);
    }

    BaseDataVariableState MakeArray(NodeState parent, string name, NodeId dataType, int length, object value)
    {
        var v = new BaseDataVariableState(parent)
        {
            SymbolicName = name, ReferenceTypeId = ReferenceTypes.Organizes, TypeDefinitionId = VariableTypeIds.BaseDataVariableType,
            NodeId = new NodeId(name, NamespaceIndex), BrowseName = new QualifiedName(name, NamespaceIndex), DisplayName = name,
            DataType = dataType, ValueRank = ValueRanks.OneDimension, ArrayDimensions = new ReadOnlyList<uint>(new List<uint> { (uint)length }),
            AccessLevel = AccessLevels.CurrentReadOrWrite, UserAccessLevel = AccessLevels.CurrentReadOrWrite,
            Historizing = false, Value = value, StatusCode = StatusCodes.Good, Timestamp = DateTime.UtcNow,
        };
        parent.AddChild(v);
        return v;
    }

    void ForceNextRefresh(Unit u)
    {
        lock (Lock) { u.LastBits = Array.Empty<bool>(); u.LastWords = Array.Empty<ushort>(); }
    }

    void TimerTick()
    {
        try { _refreshProbe?.Invoke(); Refresh(); }
        catch (ObjectDisposedException) { /* server stopping */ }
        catch (Exception e)
        {
            // A timer-thread exception would take the whole process down. Count it and try again on the next tick.
            Interlocked.Increment(ref _refreshErrors);
            Utils.LogError(e, "PLC node refresh failed");
        }
    }

    /// <summary>Copies PlcMemory into the nodes and notifies subscribers, only when something changed.</summary>
    public void Refresh()
    {
        try
        {
            foreach (var u in _units)
            {
                var bits = u.Machine.Memory.GetBits();
                var words = u.Machine.Memory.GetWords(0, u.Machine.Memory.WordCount);
                lock (Lock)
                {
                    if (u.Bits is null || u.Words is null) continue;
                    var now = DateTime.UtcNow;
                    if (!bits.AsSpan().SequenceEqual(u.LastBits))
                    {
                        u.LastBits = bits;
                        u.Bits.Value = bits.Clone(); u.Bits.Timestamp = now; u.Bits.ClearChangeMasks(SystemContext, false);
                    }
                    if (!words.AsSpan().SequenceEqual(u.LastWords))
                    {
                        u.LastWords = words;
                        u.Words.Value = words.Clone(); u.Words.Timestamp = now; u.Words.ClearChangeMasks(SystemContext, false);
                    }
                }
            }
        }
        catch (ObjectDisposedException) { /* server stopping */ }
    }

    ServiceResult OnWriteBits(Unit u, NumericRange range, object value)
    {
        if (!TryRange(range, u.Machine.Memory.BitCount, value, out var begin, out var count, out var fail)) return fail;
        if (value is not bool[] items) return StatusCodes.BadTypeMismatch;
        // Ownership of every bit first, so a rejected write changes nothing.
        for (int i = 0; i < count; i++)
            if (u.Machine.Map.OwnerOfBit(begin + i) != PlcWriter.Host)
                return ServiceResult.Create(StatusCodes.BadUserAccessDenied, "bit {0} is not host-owned", begin + i);
        for (int i = 0; i < count; i++)
        {
            u.Host.SetBit(begin + i, items[i]);
            u.Machine.HostBitWritten?.Invoke(begin + i, items[i]);
        }
        ForceNextRefresh(u);
        return ServiceResult.Good;
    }

    ServiceResult OnWriteWords(Unit u, NumericRange range, object value)
    {
        if (!TryRange(range, u.Machine.Memory.WordCount, value, out var begin, out var count, out var fail)) return fail;
        if (value is not ushort[] items) return StatusCodes.BadTypeMismatch;
        try { u.Host.SetWords(begin, items); }
        catch (InvalidOperationException e) { return ServiceResult.Create(StatusCodes.BadUserAccessDenied, "{0}", e.Message); }
        ForceNextRefresh(u);
        return ServiceResult.Good;
    }

    static bool TryRange(NumericRange range, int size, object value, out int begin, out int count, out ServiceResult fail)
    {
        begin = 0; count = 0; fail = ServiceResult.Good;
        if (range == NumericRange.Empty || range.SubRanges != null)
        {
            // Whole-array writes from the host side would overwrite equipment-owned words and bits.
            fail = ServiceResult.Create(StatusCodes.BadNotSupported, "whole-array writes are rejected; write an IndexRange inside the host-owned area");
            return false;
        }
        var end = range.End < 0 ? range.Begin : range.End; // "16" means element 16 only
        if (range.Begin < 0 || end < range.Begin || end >= size)
        {
            fail = StatusCodes.BadIndexRangeNoData;
            return false;
        }
        begin = range.Begin;
        count = end - range.Begin + 1;
        if (value is Array a && a.Length != count) { fail = StatusCodes.BadIndexRangeInvalid; return false; }
        return true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer?.Dispose();
        base.Dispose(disposing);
    }
}
