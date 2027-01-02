// 定级：一级（按对发布、监听入口唯一归属及成员换代）。
using System.Collections.Concurrent;
using System.Net.Sockets;
using DfoServer.Game.Party;

namespace DfoServer.Network.Relay;

internal sealed partial class PartyUdpRelay
{
    // 临时小队可能在队长返城投影前已经拆掉。只携带本代提示资格，不延长端点或路由寿命。
    sealed class Prompt { internal bool Written; }
    sealed record ReturnPrompt(ushort Party, long Membership, bool Temporary, long Epoch, long Visit,
        PartyRelayAutoCache.Pair Pair, Prompt Ticket);
    readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, ReturnPrompt> returnPrompts = new();

    // 队号及全员连接、成员代次、选角身份由 AutoGroup 的名册绑定；换成员时一并丢弃。
    internal readonly record struct CampKey(Guid Instance, SemaphoreSlim Commands, long Visit);
    sealed class AutoGroup
    {
        internal readonly List<AutoEdge> Edges = [];
        internal UdpRelayParticipant[] Roster = [];
        internal long Revision, PartyRevision;
        internal CampKey? Camp;
        internal bool ReplanPending;
        internal Prompt Ticket = new();
    }

    sealed class AutoEdge(UdpRelayParticipant a, UdpRelayParticipant b, PartyRelayAutoCache.Pair? pair)
    {
        internal readonly object Gate = new();
        internal readonly UdpRelayParticipant A = a, B = b;
        internal PartyRelayAutoCache.Pair? Pair = pair;
        internal AutoDirection? AB, BA;
        internal bool Active = true, Forwarded;
        internal volatile bool APublished, BPublished, SampleRecorded;
        internal bool Current => Active && A.Current() && B.Current();
        internal bool Relay => AB is not null;
    }

    sealed class AutoDirection(AutoEdge edge, uint address, int ingress)
    {
        internal readonly AutoEdge Edge = edge;
        internal readonly (uint Address, int Port) Entry = (address, ingress);
        internal AutoDirection Reverse = null!;
        internal Source Source;
        internal System.Net.IPEndPoint? Endpoint;
        internal long Seen;
    }

    readonly Dictionary<ushort, AutoGroup> autoGroups = [];
    readonly ConcurrentDictionary<(object Source, object Target), AutoEdge> autoPairs = new();
    readonly ConcurrentDictionary<(uint Address, int Port), AutoDirection> autoEntries = new();
    readonly Dictionary<(uint Address, int Port), (UdpRelayParticipant Source, UdpRelayParticipant Target, long At)> autoRetired = [];
    PartyRelayAutoCache? autoCache;
    readonly (long Projected, long Failed)[]? shadowNat;
    long autoRevision;
    PartyRelayMode partyMode;
    readonly Dictionary<ushort, PartyRelayMode> partyModes = [];

    internal void SetPartyRoster(ushort id, UdpRelayParticipant[] roster, long partyRevision = 0)
    {
        lock (gate)
        {
            if (roster.Length >= 2) partyModes.TryAdd(id, partyMode);
            switch (partyModes.GetValueOrDefault(id))
            {
                case PartyRelayMode.Auto: SetAutoRoster(id, roster, partyRevision); break;
                case PartyRelayMode.On: SetRoster(UdpRelayGroup.Party(id), Guid.Empty, roster); break;
            }
            if (roster.Length < 2) partyModes.Remove(id);
        }
    }

    internal PartyEndpointRow[]? RewriteParty(ushort id, long partyRevision, object recipient, UdpRelayMemberIdentity[] roster, PartyEndpointRow[] rows, out Action? written, out Func<bool>? current, CampKey? camp = null)
    {
        lock (gate)
        {
            written = null;
            current = null;
            return partyModes.GetValueOrDefault(id) switch
            {
                PartyRelayMode.Auto => RewriteAuto(id, partyRevision, recipient, roster, rows, out written, out current, camp),
                PartyRelayMode.On => Rewrite(UdpRelayGroup.Party(id), rows, recipient: recipient),
                _ => rows
            };
        }
    }

    internal static string? AnswerMode(PartyUdpRelay? relay, string line)
    {
        var args = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (args.Length == 0 || args[0] != "party-relay") return null;
        if (relay is null)
            return args.Length == 1 ? "OK Off" : "ERR UDP监听未配置，启用须在启动时指定 Auto 或 On";
        lock (relay.gate)
        {
            if (args.Length == 1) return "OK " + relay.partyMode;
            PartyRelayMode? next = args.Length == 2 ? args[1].ToLowerInvariant() switch
            {
                "off" => PartyRelayMode.Off, "auto" => PartyRelayMode.Auto, "on" => PartyRelayMode.On, _ => null
            } : null;
            if (next is null) return "ERR party-relay [Off|Auto|On]";
            // 已发布的队伍继续使用原模式，真实重组后才采用新值。Arena 不经过此入口。
            relay.PruneAutoRetired();
            relay.partyMode = next.Value;
            return "OK " + relay.partyMode;
        }
    }

    internal void SetAutoRoster(ushort id, UdpRelayParticipant[] roster, long partyRevision = 0)
    {
        lock (gate)
        {
            if (!autoGroups.TryGetValue(id, out var group))
            {
                if (roster.Length < 2) return;
                autoGroups.Add(id, group = new());
            }
            if (!group.Roster.Select((p, i) => i < roster.Length && SameParticipant(p, roster[i])).All(same => same) ||
                group.Roster.Length != roster.Length)
            {
                group.Revision = ++autoRevision;
                group.Camp = null;
                group.ReplanPending = false;
                // 队友增减会换名册版本，但原队长本次行程的回营提示和场景提示仍共用一次写成凭据。
                if (!roster.Any(p => returnPrompts.TryGetValue(p.Session, out var pending) &&
                    pending.Party == id && pending.Membership == p.Epoch && pending.Epoch == p.SelectionEpoch &&
                    ReferenceEquals(pending.Ticket, group.Ticket))) group.Ticket = new();
            }
            foreach (var edge in group.Edges.ToArray())
                if (!roster.Any(p => SameParticipant(p, edge.A)) || !roster.Any(p => SameParticipant(p, edge.B)))
                {
                    RetireAuto(edge);
                    group.Edges.Remove(edge);
                }
            group.PartyRevision = partyRevision;
            group.Roster = roster;
            if (roster.Length < 2) autoGroups.Remove(id);
        }
    }

    void ForgetAuto(object session)
    {
        foreach (var (id, group) in autoGroups.ToArray())
            if (group.Roster.Any(p => ReferenceEquals(p.Session, session)))
                SetAutoRoster(id, group.Roster.Where(p => !ReferenceEquals(p.Session, session)).ToArray(), group.PartyRevision);
    }

    PartyRelayAutoCache.Pair? AutoPair(UdpRelayParticipant first, UdpRelayParticipant second)
    {
        if (first.Account is not { } a || second.Account is not { } b ||
            !peers.TryGetValue(first.Session, out var pa) || !peers.TryGetValue(second.Session, out var pb)) return null;
        return PartyRelayAutoCache.Pair.Of(new(a, pa.Address), new(b, pb.Address));
    }

    void PlanAuto(ushort id, AutoGroup group, PartyEndpointRow[] rows, bool reconnect)
    {
        var roster = group.Roster;
        autoCache ??= new(clock);
        PruneAutoRetired();
        for (int i = 0; i < roster.Length; i++)
        for (int j = i + 1; j < roster.Length; j++)
        {
            var a = roster[i];
            var b = roster[j];
            // 端点未齐时不能把未发布的边永久定为 L1；双方上报后的首次完整名册再决定。
            if (!rows.Any(row => row.Actor == a.Actor) || !rows.Any(row => row.Actor == b.Actor)) continue;
            var prior = FindEdge(group, a.Session, b.Session);
            if (prior is not null && (!reconnect || prior.Relay)) continue;
            var pair = AutoPair(a, b);
            var edge = new AutoEdge(a, b, pair);
            if (pair is { } key && autoCache.Contains(key) && TryPorts(a, b, out int pa, out int pb))
            {
                if (prior is not null)
                {
                    RetireAuto(prior);
                    group.Edges.Remove(prior);
                    group.Revision = ++autoRevision;
                }
                var ab = edge.AB = new(edge, peers[a.Session].Address, pb);
                var ba = edge.BA = new(edge, peers[b.Session].Address, pa);
                ab.Reverse = ba;
                ba.Reverse = ab;
                autoEntries[ab.Entry] = ab;
                autoEntries[ba.Entry] = ba;
            }
            else if (prior is not null) continue;
            group.Edges.Add(edge);
            autoPairs[(a.Session, b.Session)] = edge;
            autoPairs[(b.Session, a.Session)] = edge;
            log?.Write("party_relay_auto_planned", new { Party = id, group.Revision, A = a.Actor, B = b.Actor, Route = edge.Relay ? "l2" : "l1" });
        }
    }

    static AutoEdge? FindEdge(AutoGroup group, object a, object b) => group.Edges.Find(edge =>
        ReferenceEquals(edge.A.Session, a) && ReferenceEquals(edge.B.Session, b) ||
        ReferenceEquals(edge.A.Session, b) && ReferenceEquals(edge.B.Session, a));

    bool TryPorts(UdpRelayParticipant a, UdpRelayParticipant b, out int pa, out int pb)
    {
        pa = pb = -1;
        if (!a.Current() || !b.Current() || !peers.TryGetValue(a.Session, out var first) ||
            !peers.TryGetValue(b.Session, out var second) || first.Address == second.Address) return false;
        // 每个收件人按边收到对端端口，入口只需在来源公网 IP 内唯一。
        for (int i = 0; i < ports.Length; i++)
        {
            if (!CanReserve(second.Address, i, b, a)) continue;
            for (int j = 0; j < ports.Length; j++)
            {
                if (i == j || !CanReserve(first.Address, j, a, b)) continue;
                (pa, pb) = (i, j);
                return true;
            }
        }
        return false;
    }

    bool CanReserve(uint address, int port, UdpRelayParticipant source, UdpRelayParticipant target)
    {
        var entry = (address, port);
        if (autoEntries.ContainsKey(entry) ||
            LegacyPublishedRetired(ports[port], address, Now()) ||
            ports[port].Retired.Any(row => row.Key.Address == address && Now() - row.Value.At < RetiredSourceMs) || groups.Values.Any(group => group.ByPort[port] is not null &&
            group.ByPort.Any(m => m is not null && m.Index != port && m.Peer.Address == address))) return false;
        return !autoRetired.TryGetValue(entry, out var retired) || Now() - retired.At >= RetiredSourceMs ||
            ReferenceEquals(retired.Source.Session, source.Session) && ReferenceEquals(retired.Target.Session, target.Session) &&
            retired.Source.Actor == source.Actor && retired.Target.Actor == target.Actor &&
            retired.Source.SelectionEpoch == source.SelectionEpoch && retired.Target.SelectionEpoch == target.SelectionEpoch;
    }

    static bool LegacyPublishedRetired(Port port, uint address, long now) =>
        port.RetiredPublished.TryGetValue(address, out long retired) && now - retired < RetiredSourceMs;

    bool AutoOwnsEntry(uint address, int port) => autoEntries.ContainsKey((address, port)) ||
        autoRetired.TryGetValue((address, port), out var retired) && Now() - retired.At < RetiredSourceMs;

    bool LegacyConflicts(Group group, UdpRelayParticipant participant, Peer peer, int index, UdpRelayParticipant[] roster)
    {
        long now = Now();
        bool Occupied(uint address, int ingress)
        {
            var port = ports[ingress];
            return AutoOwnsEntry(address, ingress) ||
                port.ArenaRetired.TryGetValue(address, out var old) && now - old.At < RetiredSourceMs ||
                group.Key.ArenaInstance != Guid.Empty && LegacyPublishedRetired(port, address, now);
        }
        return group.ByPort.Any(m => m is not null && Occupied(peer.Address, m.Index)) ||
            roster.Any(p => !SameParticipant(p, participant) && peers.TryGetValue(p.Session, out var other) && Occupied(other.Address, index));
    }

    void RetireAuto(AutoEdge edge)
    {
        lock (edge.Gate)
        {
            edge.Active = false;
            autoPairs.TryRemove((edge.A.Session, edge.B.Session), out _);
            autoPairs.TryRemove((edge.B.Session, edge.A.Session), out _);
            if (edge.AB is null || edge.BA is null) return;
            PruneAutoRetired();
            autoEntries.TryRemove(edge.AB.Entry, out _);
            autoEntries.TryRemove(edge.BA.Entry, out _);
            autoRetired[edge.AB.Entry] = (edge.A, edge.B, Now());
            autoRetired[edge.BA.Entry] = (edge.B, edge.A, Now());
        }
    }

    internal void MaintainAutoRetired()
    {
        lock (gate)
        {
            PruneAutoRetired();
            long now = Now();
            foreach (var port in ports)
            {
                // 低流量下也释放旧来源对已结束会话的引用，不能只在达到上限时回收。
                if (!port.Retired.IsEmpty) PruneRetired(port, now);
                foreach (var row in port.ArenaRetired)
                    if (now - row.Value.At >= RetiredSourceMs) port.ArenaRetired.Remove(row.Key);
                foreach (var row in port.RetiredPublished)
                    if (now - row.Value >= RetiredSourceMs) port.RetiredPublished.TryRemove(row.Key, out _);
            }
        }
    }

    void PruneAutoRetired()
    {
        long now = Now();
        foreach (var row in autoRetired.Where(row => now - row.Value.At >= RetiredSourceMs).ToArray())
            autoRetired.Remove(row.Key);
    }

    internal PartyEndpointRow[]? RewriteAuto(ushort id, long partyRevision, object recipient, UdpRelayMemberIdentity[] roster, PartyEndpointRow[] rows, out Action? written, out Func<bool>? current, CampKey? camp = null)
    {
        written = null;
        current = null;
        lock (gate)
        {
            if (!autoGroups.TryGetValue(id, out var group) || group.PartyRevision != partyRevision || group.Roster.Length != roster.Length ||
                !group.Roster.All(p => roster.Contains(p.Identity)) ||
                !group.Roster.Any(p => ReferenceEquals(p.Session, recipient) && p.Current())) return null;
            // 每组至多一个汇合责任。缺端点保留到下一次上报；离营、换团或小队换代即失效。
            if (group.Camp != camp)
            {
                group.Camp = camp;
                group.ReplanPending = camp.HasValue;
            }
            bool reconnect = group.ReplanPending && rows.Length == roster.Length &&
                group.Roster.All(p => p.Current() && peers.ContainsKey(p.Session) && rows.Any(r => r.Actor == p.Actor));
            PlanAuto(id, group, rows, reconnect);
            if (reconnect) group.ReplanPending = false;
            long revision = group.Revision;
            // 阶段推进可沿用已准入名册。名册修订变化（含换队长）作废整批余帧。
            current = () =>
            {
                lock (gate) return autoGroups.GetValueOrDefault(id) == group && group.Revision == revision &&
                    group.PartyRevision == partyRevision && group.Roster.All(p => p.Current());
            };
            List<(AutoEdge Edge, bool IsA)> published = [];
            for (int i = 0; i < rows.Length; i++)
            {
                var member = group.Roster.FirstOrDefault(p => p.Actor == rows[i].Actor);
                if (member is null || FindEdge(group, recipient, member.Session) is not { } edge || !edge.Current) continue;
                bool isA = ReferenceEquals(edge.A.Session, recipient);
                published.Add((edge, isA));
                if ((isA ? edge.AB : edge.BA) is { } direction)
                    rows[i] = rows[i] with { Endpoint = rows[i].Endpoint with
                        { InnerAddress = advertised, OuterAddress = advertised, Port = ports[direction.Entry.Port].Number } };
            }
            if (published.Count != 0) written = () => MarkPublished(id, published);
            return rows;
        }
    }

    void MarkPublished(ushort id, List<(AutoEdge Edge, bool IsA)> rows)
    {
        lock (gate)
            foreach (var (edge, isA) in rows)
            {
                if (!edge.Current || (isA ? edge.APublished : edge.BPublished)) continue;
                if (!edge.Relay) edge.Pair ??= AutoPair(edge.A, edge.B);
                if (isA) edge.APublished = true;
                else edge.BPublished = true;
                if (!edge.Relay && edge.APublished && edge.BPublished && edge.Pair is not null && shadowNat is not null)
                {
                    shadowNat[peers[edge.A.Session].Nat].Projected++;
                    shadowNat[peers[edge.B.Session].Nat].Projected++;
                }
                log?.Write("party_relay_auto_projected", new { Party = id, A = edge.A.Actor, B = edge.B.Actor,
                    Recipient = isA ? edge.A.Actor : edge.B.Actor, Complete = edge.APublished && edge.BPublished, Route = edge.Relay ? "l2" : "l1" });
            }
    }

    internal bool NeedsAutoNativeSample(object source, object target) =>
        autoPairs.TryGetValue((source, target), out var edge) && !edge.SampleRecorded && edge.APublished && edge.BPublished;

    internal Action? AutoNativeWritten(ushort id, object source, object target,
        (UdpRelayMemberIdentity Member, long Visit, bool Temporary)? captain = null)
    {
        lock (gate)
        {
            if (!autoGroups.TryGetValue(id, out var group) || FindEdge(group, source, target) is not { } edge ||
                !edge.Current || !edge.APublished || !edge.BPublished || edge.SampleRecorded || edge.Pair is null) return null;
            var ticket = group.Ticket;
            return () =>
            {
                lock (gate)
                {
                    if (!edge.Current || edge.SampleRecorded || AutoPair(edge.A, edge.B) != edge.Pair) return;
                    edge.SampleRecorded = true;
                    if (!edge.Relay)
                    {
                        var pair = edge.Pair.Value;
                        autoCache!.Record(pair);
                        if (captain is { } leader && ReferenceEquals(ticket, group.Ticket) && !ticket.Written &&
                            group.Roster.FirstOrDefault(row => row.Identity == leader.Member && row.Current()) is { } owner &&
                            TryPorts(edge.A, edge.B, out _, out _))
                            returnPrompts.AddOrUpdate(leader.Member.Session,
                                new(id, owner.Epoch, leader.Temporary, leader.Member.SelectionEpoch, leader.Visit, pair, ticket));
                        if (shadowNat is not null)
                        {
                            byte a = peers[edge.A.Session].Nat, b = peers[edge.B.Session].Nat;
                            shadowNat[a].Failed++;
                            shadowNat[b].Failed++;
                            log?.Write("party_relay_auto_shadow", new { Party = id, NatA = a, NatB = b,
                                ProjectedA = shadowNat[a].Projected, FailedA = shadowNat[a].Failed,
                                ProjectedB = shadowNat[b].Projected, FailedB = shadowNat[b].Failed, DistinctFailedPeersA = autoCache.FailedPeers(pair.First),
                                DistinctFailedPeersB = autoCache.FailedPeers(pair.Second) });
                        }
                    }
                    log?.Write("party_relay_auto_native", new { Party = id, A = edge.A.Actor, B = edge.B.Actor, Route = edge.Relay ? "l2" : "l1" });
                }
            };
        }
    }

    internal (int Groups, int Pairs, int Entries) AutoRouteCounts
    {
        get { lock (gate) return (autoGroups.Count, autoPairs.Count, autoEntries.Count); }
    }

    internal (long Generation, string Route) AutoRoute(ushort id, object source, object target)
    {
        lock (gate)
            return autoGroups.TryGetValue(id, out var group) && FindEdge(group, source, target) is { Current: true } edge
                ? (group.Revision, !edge.APublished || !edge.BPublished ? "partial" : edge.Relay ? "l2" : "l1") : (0, "unknown");
    }

    internal (Func<bool> Current, Action Written)? ReturnHint(object recipient, long epoch, long visit, ushort? party, long membership)
    {
        lock (gate)
        {
            if (!returnPrompts.TryGetValue(recipient, out var pending) || pending.Epoch != epoch || pending.Visit != visit ||
                pending.Ticket.Written || autoCache?.Contains(pending.Pair) != true) return null;
            // 同编号重建也会推进成员代次。只有自动临时队一次拆散后，允许散人收到原行程提示。
            if (party is null ? !pending.Temporary || membership != pending.Membership + 1 :
                party != pending.Party || membership != pending.Membership) return null;
            bool Current()
            {
                lock (gate) return !pending.Ticket.Written && returnPrompts.TryGetValue(recipient, out var latest) &&
                    ReferenceEquals(latest, pending) && autoCache.Contains(pending.Pair);
            }
            void Written() { lock (gate) pending.Ticket.Written = true; }
            return (Current, Written);
        }
    }

    internal (Func<bool> Current, Action Written)? AutoHint(ushort id, object recipient)
    {
        lock (gate)
        {
            if (autoCache is null || !autoGroups.TryGetValue(id, out var group) || group.Ticket.Written ||
                !group.Roster.Any(p => ReferenceEquals(p.Session, recipient))) return null;
            long revision = group.Revision;
            var ticket = group.Ticket;
            bool Eligible() => group.Edges.Any(e => !e.Relay && e.APublished && e.BPublished &&
                e.Pair is { } pair && autoCache.Contains(pair) && TryPorts(e.A, e.B, out _, out _));
            if (!Eligible()) return null;
            bool Current()
            {
                lock (gate) return group.Revision == revision && !group.Ticket.Written && Eligible();
            }
            void Written()
            {
                lock (gate) ticket.Written = true;
            }
            return (Current, Written);
        }
    }

    bool TryReceiveAuto(int ingress, Source source, ReadOnlyMemory<byte> payload, long now,
        CancellationToken cancel, out ValueTask forwarding)
    {
        forwarding = default;
        if (!autoEntries.TryGetValue((source.Address, ingress), out var direction)) return false;
        var port = ports[ingress];
        if (LegacyPublishedRetired(port, source.Address, now) ||
            port.Retired.TryGetValue(source, out var retired) && now - retired.At < RetiredSourceMs) return true;
        var edge = direction.Edge;
        lock (edge.Gate)
        {
            // 入口与边对象一起退役，迟到快路径不能继承新目标。
            if (!edge.Current || !autoEntries.TryGetValue(direction.Entry, out var current) || !ReferenceEquals(current, direction)) return true;
            if (direction.Endpoint is null || direction.Source != source)
            {
                if (direction.Endpoint is not null && now - direction.Seen < RebindIdleMs) return true;
                direction.Source = source;
                direction.Endpoint = source.EndPoint();
                Interlocked.Increment(ref learned);
            }
            direction.Seen = now;
            var reverse = direction.Reverse;
            if (reverse.Endpoint is null || !ReferenceEquals(reverse.Reverse, direction) || !ReferenceEquals(reverse.Edge, edge) ||
                !autoEntries.TryGetValue(reverse.Entry, out var liveReverse) || !ReferenceEquals(liveReverse, reverse)) return true;
            forwarding = CountAutoSend(ports[reverse.Entry.Port].Socket.SendToAsync(payload, SocketFlags.None, reverse.Endpoint, cancel), edge);
        }
        return true;
    }

    async ValueTask CountAutoSend(ValueTask<int> send, AutoEdge edge)
    {
        try
        {
            await send;
            Interlocked.Increment(ref forwarded);
            lock (edge.Gate)
            {
                if (edge.Forwarded) return;
                edge.Forwarded = true;
                log?.Write("party_relay_auto_forwarded", new { A = edge.A.Actor, B = edge.B.Actor });
            }
        }
        catch (SocketException) { }
    }
}
