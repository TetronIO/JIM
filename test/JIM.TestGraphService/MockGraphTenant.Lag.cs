// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Text.Json.Nodes;

namespace JIM.TestGraphService;

/// <summary>
/// The fake tenant's lag (#3220): reads answered from before the writes that precede them, as Microsoft Graph answers
/// while its replicas catch up. A live tenant answers late only when it happens to, so what JIM does about it could not
/// be proven on purpose; with a lag set, it can be, every time.
/// </summary>
/// <remarks>
/// <para>
/// A write always lands: the tenant holds the new state at once, and another write sees it. What lags is what a read is
/// answered with. Each object written while a lag is set keeps the state reads still answer with (<see cref="_behind"/>,
/// <see cref="_unlisted"/>, <see cref="_membersBehind"/>) until it has been read as many times as the lag asks, or the
/// harness catches the tenant up.
/// </para>
/// <para>
/// A delta round is not held back for a changed object or a changed membership: Graph's changes are answered apart
/// from its reads, and a round that reports a change the read does not show yet is exactly what a Delta Import has to
/// cope with. A created object is held back from rounds as it is from lists, and reported once it is listed.
/// </para>
/// <para>
/// Not lagged: a deletion, a user's manager, a group's owners, and counts (<c>$count</c>).
/// </para>
/// </remarks>
public partial class MockGraphTenant
{
    private GraphLag _lag = GraphLag.None;

    /// <summary>Objects read as they were before a change, by id, and how many more reads answer so; null until caught up.</summary>
    private readonly Dictionary<string, (JsonObject AsItWas, int? Reads)> _behind = [];

    /// <summary>Created objects no list or delta round holds yet, by id, and how many more list reads leave them out.</summary>
    private readonly Dictionary<string, (string Collection, int? Reads)> _unlisted = [];

    /// <summary>
    /// Groups whose members read as they were before a change, by id, and how many more reads answer so. No members at
    /// all, null, is a group just made, whose members are not found yet.
    /// </summary>
    private readonly Dictionary<string, (MemberList? AsTheyWere, int? Reads)> _membersBehind = [];

    /// <summary>What has caught up since the lag was last set, as reads answered it before, for <see cref="FallBehind"/>.</summary>
    private readonly Dictionary<string, JsonObject> _caughtUpObjects = [];

    private readonly Dictionary<string, MemberList?> _caughtUpMembers = [];

    private readonly List<GraphRequestLogEntry> _requestLog = [];

    /// <summary>
    /// Whether the tenant keeps every Graph request it answers for <see cref="RequestLog"/>, so a test can assert what
    /// JIM asked of Graph and what it did not. Off unless a test asks: a scale run makes millions of requests.
    /// </summary>
    public bool LogsRequests { get; set; }

    /// <summary>
    /// The Graph requests answered while <see cref="LogsRequests"/> was on, in order, each request of a <c>$batch</c>
    /// on its own. Token requests and requests refused by throttling are not Graph operations and are not logged.
    /// </summary>
    public IReadOnlyList<GraphRequestLogEntry> RequestLog
    {
        get
        {
            lock (_gate)
                return _requestLog.ToList();
        }
    }

    /// <summary>The lag in force and what it holds back at this moment.</summary>
    public GraphLagStatus LagStatus
    {
        get
        {
            lock (_gate)
                return Status();
        }
    }

    /// <summary>
    /// Sets how reads lag the writes that follow, as Graph's do (#3220). A kind switched off shows at once everything of
    /// that kind that was held back, so <see cref="GraphLag.None"/> returns the tenant to reading its own writes.
    /// </summary>
    /// <returns>The lag now in force and what it still holds back.</returns>
    public GraphLagStatus LagReads(GraphLag lag)
    {
        ArgumentNullException.ThrowIfNull(lag);
        lock (_gate)
        {
            _lag = lag with { Reads = Math.Max(0, lag.Reads) };
            _caughtUpObjects.Clear();
            _caughtUpMembers.Clear();
            if (!_lag.Properties)
                _behind.Clear();
            if (!_lag.Members)
                _membersBehind.Clear();
            if (!_lag.Creations)
                ListEveryCreation();

            return Status();
        }
    }

    /// <summary>
    /// Shows every read everything held back, as replicas that have all received the writes answer. The lag stays set
    /// for writes made afterwards.
    /// </summary>
    /// <returns>What had been held back.</returns>
    public GraphLagStatus CatchUp()
    {
        lock (_gate)
        {
            var held = Status();
            foreach (var (id, (asItWas, _)) in _behind)
                _caughtUpObjects[id] = asItWas;
            foreach (var (groupId, (asTheyWere, _)) in _membersBehind)
                _caughtUpMembers[groupId] = asTheyWere;

            _behind.Clear();
            _membersBehind.Clear();
            ListEveryCreation();
            return held;
        }
    }

    /// <summary>
    /// Answers the next <paramref name="reads"/> reads of everything that has caught up since the lag was last set from
    /// before its write again, as a replica that never received the write answers a later read: what makes a value JIM
    /// has already seen confirmed read as its earlier value. Zero holds them back until <see cref="CatchUp"/>. A created
    /// object stays listed: one that left a list again would read as deleted.
    /// </summary>
    /// <returns>What is now held back.</returns>
    public GraphLagStatus FallBehind(int reads)
    {
        lock (_gate)
        {
            foreach (var (id, asItWas) in _caughtUpObjects.Where(o => Exists(o.Key)))
                _behind[id] = (asItWas, ReadsToAnswer(reads));
            foreach (var (groupId, asTheyWere) in _caughtUpMembers.Where(m => Group(m.Key) != null))
                _membersBehind[groupId] = (asTheyWere, ReadsToAnswer(reads));

            _caughtUpObjects.Clear();
            _caughtUpMembers.Clear();
            return Status();
        }
    }

    private GraphLagStatus Status() => new(_lag, _behind.Count, _unlisted.Count, _membersBehind.Count);

    /// <summary>How many reads a lag of <paramref name="reads"/> answers from before a write; null, for zero, is until caught up.</summary>
    private static int? ReadsToAnswer(int reads) => reads > 0 ? reads : null;

    /// <summary>
    /// Called before an object's properties are changed: while properties lag, reads go on answering with the object as
    /// it stands now. An object changed twice still reads as it was before the first change, and one no list holds yet
    /// has no earlier state to answer with.
    /// </summary>
    private void HoldBackObject(JsonObject graphObject)
    {
        var id = (string)graphObject["id"]!;
        if (_lag.Properties && !_behind.ContainsKey(id) && !_unlisted.ContainsKey(id))
            _behind[id] = ((JsonObject)graphObject.DeepClone(), ReadsToAnswer(_lag.Reads));
    }

    /// <summary>Called when an object is created: while creations lag, no list or delta round holds it yet.</summary>
    /// <returns>Whether the creation is held back.</returns>
    private bool HoldBackCreation(string collection, string id)
    {
        if (!_lag.Creations)
            return false;

        _unlisted[id] = (collection, ReadsToAnswer(_lag.Reads));
        return true;
    }

    /// <summary>
    /// Called before a group's members are changed: while members lag, a read of them goes on answering with the
    /// members as they stand now. A group no list holds yet is reported, once listed, as it then stands, so it holds
    /// nothing back.
    /// </summary>
    private void HoldBackMembers(string groupId)
    {
        if (!_lag.Members || _membersBehind.ContainsKey(groupId) || _unlisted.ContainsKey(groupId))
            return;

        var asTheyWere = new MemberList();
        foreach (var member in Members.GetValueOrDefault(groupId) ?? [])
            asTheyWere.Add(member);
        _membersBehind[groupId] = (asTheyWere, ReadsToAnswer(_lag.Reads));
    }

    /// <summary>
    /// Called when a group is made: while members lag, a read of its members does not find the group yet, as Graph
    /// answers for a group just made though it lists it and reads it by its id (#3202).
    /// </summary>
    private void HoldBackMembersOfNewGroup(string groupId)
    {
        if (_lag.Members)
            _membersBehind[groupId] = (null, ReadsToAnswer(_lag.Reads));
    }

    /// <summary>An object as a list would answer it, without counting a read: null if no list holds it yet.</summary>
    private JsonObject? AsListedUncounted(JsonObject graphObject)
    {
        if (_unlisted.Count == 0 && _behind.Count == 0)
            return graphObject;

        var id = (string)graphObject["id"]!;
        if (_unlisted.ContainsKey(id))
            return null;
        return _behind.TryGetValue(id, out var behind) ? behind.AsItWas : graphObject;
    }

    /// <summary>An object as a list answers it: as it was before a change still held back, or not at all if no list holds it yet.</summary>
    private JsonObject? AsListed(JsonObject graphObject)
    {
        if (_unlisted.Count == 0)
            return AsRead(graphObject);

        var id = (string)graphObject["id"]!;
        if (!_unlisted.TryGetValue(id, out var unlisted))
            return AsRead(graphObject);

        if (unlisted.Reads is null or > 1)
            _unlisted[id] = (unlisted.Collection, unlisted.Reads - 1);
        else
            List(id, unlisted.Collection);
        return null;
    }

    /// <summary>An object as a read answers it: as it was before a change still held back, counting the read.</summary>
    private JsonObject AsRead(JsonObject graphObject)
    {
        if (_behind.Count == 0)
            return graphObject;

        var id = (string)graphObject["id"]!;
        if (!_behind.TryGetValue(id, out var behind))
            return graphObject;

        if (behind.Reads is null or > 1)
        {
            _behind[id] = (behind.AsItWas, behind.Reads - 1);
        }
        else
        {
            _behind.Remove(id);
            _caughtUpObjects[id] = behind.AsItWas;
        }

        return behind.AsItWas;
    }

    /// <summary>
    /// A group's members as a read lagging a change answers them: as they were before it, or null for a group just made,
    /// whose members are not found yet. Counted once a read, on its first page.
    /// </summary>
    /// <returns>Whether the group's members are held back.</returns>
    private bool TryMembersBehind(string groupId, bool firstPage, out MemberList? asTheyWere)
    {
        if (!_membersBehind.TryGetValue(groupId, out var behind))
        {
            asTheyWere = null;
            return false;
        }

        asTheyWere = behind.AsTheyWere;
        if (!firstPage || behind.Reads is null)
            return true;

        if (behind.Reads > 1)
        {
            _membersBehind[groupId] = (behind.AsTheyWere, behind.Reads - 1);
        }
        else
        {
            _membersBehind.Remove(groupId);
            _caughtUpMembers[groupId] = behind.AsTheyWere;
        }

        return true;
    }

    /// <summary>Whether a delta round reports the object yet: not while no list holds it.</summary>
    private bool IsReported(string id) => !_unlisted.ContainsKey(id);

    private void ListEveryCreation()
    {
        foreach (var (id, (collection, _)) in _unlisted.ToList())
            List(id, collection);
    }

    /// <summary>Lists a created object, and has the next delta round report it, as Graph does once its replicas hold it.</summary>
    private void List(string id, string collection)
    {
        _unlisted.Remove(id);
        if (!RecordsWrites)
            return;

        if (collection == "groups")
            _deltaEntries["groups"].Add(AsFirstReported(id));
        else
            RecordChange(collection, id);
    }

    /// <summary>Keeps a Graph request for <see cref="RequestLog"/>, when the tenant logs them.</summary>
    private void Logged(HttpMethod method, string path, int status)
    {
        if (LogsRequests)
            _requestLog.Add(new GraphRequestLogEntry(method.Method, path, status));
    }

    /// <summary>A deleted object leaves nothing held back.</summary>
    private void ForgetLag(string id)
    {
        _behind.Remove(id);
        _unlisted.Remove(id);
        _membersBehind.Remove(id);
        _caughtUpObjects.Remove(id);
        _caughtUpMembers.Remove(id);
    }
}
