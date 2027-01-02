using DfoServer.Game.Dungeons;
using DfoServer.Game.Raids;

namespace DfoServer.Game.Party;

internal sealed partial class PartyService
{
    // 只读一次不可变小队发布，不获取攻坚目录锁，不改变开战分组、战斗槽或翻牌资格。
    internal IReadOnlyDictionary<ushort, byte> DisplaySquads(RaidParty raid)
    {
        var published = Volatile.Read(ref nativeParties).BySession;
        var actors = raid.Members.ToDictionary(m => m.Actor.Session);
        var teams = new List<(PartySnapshot Party, RaidMember Leader)>();
        foreach (var captain in raid.Members)
        {
            if (!published.TryGetValue(captain.Actor.Session, out var row) ||
                !row.Members.Any(m => m.Slot == row.Snapshot.Leader && ReferenceEquals(m.Actor.Session, captain.Actor.Session)) ||
                row.Members.Any(m => !actors.TryGetValue(m.Actor.Session, out var member) || member.Actor.Epoch != m.Actor.Epoch ||
                    member.Actor.Character != m.Actor.Character.Id || !member.Actor.IsCurrent)) continue;
            teams.Add((row.Snapshot, captain));
        }
        // 保留原组号；拆出的队只占真正空槽，超出面板容量时待机，不把两队合进一个四人栏。
        var free = new SortedSet<byte>(Enumerable.Range(1, raid.Type == 0 ? 5 : 2).Select(n => (byte)n));
        var result = new Dictionary<ushort, byte>();
        List<PartySnapshot> overflow = [];
        foreach (var (party, leader) in teams.OrderBy(t => t.Leader.Slot))
        {
            if (free.Remove(leader.Squad)) Assign(party, leader.Squad);
            else overflow.Add(party);
        }
        foreach (var party in overflow)
        {
            if (free.Count == 0) break;
            byte squad = free.Min;
            free.Remove(squad);
            Assign(party, squad);
        }
        return result;

        void Assign(PartySnapshot party, byte squad)
        {
            foreach (var member in party.Members) result[member.Actor.Character.Id] = squad;
        }
    }

    // 整队退场的各收件人只在自己的 24 之后恢复。单人先走时等最后一人抵营再补齐全队。
    internal void PublishCampReturn(PartyDungeonNotice notice)
    {
        var returning = notice.Recipient;
        var session = returning.Actor.Session;
        if (session.ManualPartyScope is not { } scope || scope == Guid.Empty ||
            CurrentNative(session)?.Snapshot is not { Members.Length: > 1 } party ||
            !party.Members.Any(m => ReferenceEquals(returning, m))) return;
        bool Together() => IsPublished(party) && party.Members.All(m => m.IsCurrent() && m.Actor.Session.ManualPartyScope == scope);
        if (!Together()) return;
        var targets = party.Members.Where(m => notice.Kind == PartyDungeonNoticeKind.Departure || ReferenceEquals(m, returning) ||
            ReferenceEquals(notice.Members[0], returning) && !notice.Members.Contains(m));
        Publish(targets.Select(m =>
        {
            long visit = m.Actor.Session.TownVisit;
            return new PartyNotice(PartyNoticeKind.Updated, m, Party: party,
                Guard: () => m.Actor.Session.TownVisit == visit && Together()) { CampReunion = true };
        }), presenceChanged: false);
    }
}
