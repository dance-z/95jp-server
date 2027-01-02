using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Raids;
using DfoServer.Network.Builders;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Projection;

internal static class RaidProjection
{
    public static void Directory(GameConnectionContext context, RaidDirectoryChange change, RaidActor recipient, bool enableLuke = false)
    {
        bool Guard() => recipient.Session.CanPublishRaidDirectory(recipient, change);
        if (change.Party is { } party)
        {
            if (change.Removed || party.Started is not null)
                context.Sender.Post(0, (ushort)NotiPacketType.RAID_MODIFY, RaidPackets.RemoveRecord(party.Key), "raid_record_removed", Guard);
            else
            {
                context.Sender.Post(0, (ushort)NotiPacketType.RAID_LIST, List(party, enableLuke, context), "raid_recruiting_record", Guard);
                context.Sender.Post(0, (ushort)NotiPacketType.RAID_MODIFY, Record(party, enableLuke, context), "raid_recruiting_updated", Guard);
            }
        }
        else if (change.Waiting is { } row)
        {
            context.Sender.Post(0, (ushort)NotiPacketType.RAID_WAITING_MODIFY,
                RaidPackets.WaitingChanged(row.Actor.Character, row.Type, !change.Removed), "raid_waiting_updated", Guard);
            // 完整快照带版本守卫；并发登记使旧快照失效时，由最新变更携带完整列表，避免覆盖较新的增量。
            var rows = recipient.Session.RaidWaitingSnapshot(recipient, row.Type);
            context.Sender.Post(0, (ushort)NotiPacketType.RAID_WAITING_LIST,
                RaidPackets.WaitingList(rows.Select(w => (w.Actor.Character, w.Type)).ToArray()), "raid_waiting_snapshot",
                () => recipient.Session.CanPublishRaidWaiting(recipient, row.Type, rows));
        }
    }
    static IReadOnlyDictionary<ushort, byte>? Squads(RaidParty party) =>
        party is { Started: not null, Guide: false, Type: 0 or 1 }
            ? party.Members[0].Actor.Session.ReadRaidSquads?.Invoke(party) : null;

    public static (ushort Character, byte[] Name, byte Squad)[] Members(RaidParty party)
    {
        var squads = Squads(party);
        return party.Members.OrderBy(m => m.Slot).Select(m => (m.Actor.Character, CharacterName.Encoding.GetBytes(m.Actor.Name),
            squads?.GetValueOrDefault(m.Actor.Character) ?? m.Squad)).ToArray();
    }

    // 02349A20：mode2 原位更新，不调用 591/op3 的开窗分支。泵上只读发布和本次阶段账本。
    internal static void PostFormation(GameConnectionContext context, RaidActor actor, Guid instance, byte? queryMode = null)
    {
        byte[]? sent = null;
        byte[]? Prepare()
        {
            if (actor.Session.RegroupRaid is not { Started: { } start } raid || start.InstanceId != instance ||
                actor.Session.CurrentRaidBattle(actor) is not { } battle || battle.Instance != instance) return null;
            var (view, counts) = battle.CurrentRoster();
            var body = RaidPackets.Information(queryMode ?? 2, raid.Key, raid.TitleBytes, raid.Type, raid.Leader,
                CharacterName.Encoding.GetBytes(raid.LeaderName), Members(raid), DisplayState(raid, view),
                checked((byte)view.Phase), clearCounts: counts, recruitRoles: raid.RecruitRoles, profiles: Profiles(raid, view));
            if (queryMode is null && context.RaidRosterIdentity == (instance, actor.Epoch) &&
                context.RaidRosterDisplay is { } prior && body.AsSpan().SequenceEqual(prior)) return null;
            return sent = body;
        }
        context.Sender.PostPrepared(1, (ushort)CmdPacketType.REQUEST_RAID_INFO, RecordBudget + 20 * MemberBudget,
            Prepare, queryMode is null ? "raid_formation" : "raid_information",
            () => actor.IsCurrent && actor.Session.NativeStartedRaid?.InstanceId == instance,
            allowShorter: true, written: () =>
            {
                // 1361 的部分查询也会覆盖客户端记录或成员表；旧完整基线不再代表实际显示。
                if (queryMode is 0 or 1)
                {
                    context.RaidRosterDisplay = null;
                    return;
                }
                context.RaidRosterIdentity = (instance, actor.Epoch);
                context.RaidRosterDisplay = sent;
            });
    }
    internal static IReadOnlyDictionary<ushort, byte>? PreyPositions(RaidParty party) => party.Type == 3
        ? party.Members.ToDictionary(member => member.Actor.Character, member => member.PreyPosition) : null;
    internal static IReadOnlyDictionary<uint, byte> PreyLeaderPositions(IEnumerable<RaidParty> parties) =>
        parties.Where(party => party.Type == 3).ToDictionary(party => party.Key,
            party => party.Members.Single(member => member.Actor.Character == party.Leader).PreyPosition);
    internal static IReadOnlyDictionary<ushort, byte>? ClearCounts(RaidParty party)
    {
        if (party.Started is not { } started) return null;
        foreach (var member in party.Members)
            if (member.Actor.Session.RaidRosterClearSnapshot(member.Actor, started.InstanceId) is { } counts) return counts;
        return null;
    }
    internal static IReadOnlyDictionary<ushort, ushort>? PreyLocations(RaidParty party, AntonRaidBattleView? view) =>
        party.Type == 3 ? party.Members.ToDictionary(m => m.Actor.Character,
            m => PreyLocation(party, m.Actor, view, CurrentCharacter(m.Actor))) : null;

    static Character? CurrentCharacter(RaidActor actor)
    {
        var character = actor.Session.Selected;
        return actor.IsCurrent && character?.Id == actor.Character ? character : null;
    }

    static ushort PreyLocation(RaidParty party, RaidActor actor, AntonRaidBattleView? view, Character? character)
    {
        if (party.Type != 3 || character is null) return 0;
        if (party.Started is { } started) return view?.Instance == started.InstanceId
            ? view.PreyMemberLocations.GetValueOrDefault(actor.Character, (ushort)2) : (ushort)0;
        return character.Position is { Town: 59, Area: 2 } ? (ushort)2 : (ushort)1;
    }
    internal static IReadOnlyDictionary<(ushort Character, int Dungeon), uint>? PreyRetryDeadlines(RaidParty party, AntonRaidBattleView? view) =>
        party is { Type: 3, Guide: false, Started: { } started } && view is { } current && current.Instance == started.InstanceId
            ? current.PreyMemberRetryDeadlines : null;
    internal static (AntonRaidBattle Battle, AntonRaidBattleView View)? CombatSnapshot(RaidParty party)
    {
        if (party.Started is not { } started) return null;
        foreach (var member in party.Members)
            if (member.Actor.Session.RaidRosterBattleSnapshot(member.Actor, started.InstanceId) is { } snapshot) return snapshot;
        return null;
    }

    internal static byte DisplayState(RaidParty party, AntonRaidBattleView? view, GameConnectionContext? recipient = null) =>
        party is { Type: 3, Guide: false } && view is { PhaseExpired: true } ?
            recipient?.LukePhaseExit?.ReturnPending(view.Instance) == true ? (byte)3 : (byte)6 :
        party is { Type: 3 } && view is { State: AntonRaidBattleState.Fighting } &&
            (view.Phase == 0 && view.Symbols.GetValueOrDefault("[prepare raid]") != 1 ||
                recipient?.PreyBoardingPending(view.Instance) == true) ? (byte)1 :
            view is not null ? (byte)view.State : party.Started is null ? (byte)0 : (byte)2;

    internal static (byte[] Body, int Total, int Returned) SearchSnapshot(RaidParty[] parties,
        bool recruitingOnly = true, string name = "", uint offset = 0)
    {
        var matches = parties.Where(p => (!recruitingOnly || p.Started is null) &&
            p.Title.Contains(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        offset = Math.Min(offset, (uint)matches.Length);
        var page = matches.Skip((int)offset).Take(33).Select(SearchRow).ToArray();
        return (RaidPackets.SearchResults((uint)matches.Length, offset, page), matches.Length, page.Length);
    }

    static RaidPackets.SearchRow SearchRow(RaidParty party)
    {
        var view = CombatSnapshot(party)?.View;
        return new(party.Key, party.TitleBytes, party.Type, DisplayState(party, view), checked((byte)(view?.Phase ?? party.Started?.Phase ?? 0)),
            party.Guide, party.RecruitRoles, LeaderProfile(party, view, true), checked((byte)party.Members.Length));
    }

    internal static RaidPackets.RaidCaptain LeaderProfile(RaidParty party, AntonRaidBattleView? view, bool directory = false) =>
        Profile(party, party.Members.Single(m => m.Actor.Character == party.Leader), view, directory);

    internal static Dictionary<ushort, RaidPackets.RaidCaptain> Profiles(RaidParty party, AntonRaidBattleView? view) =>
        party.Members.ToDictionary(m => m.Actor.Character, m => Profile(party, m, view, false));

    static RaidPackets.RaidCaptain Profile(RaidParty party, RaidMember member, AntonRaidBattleView? view, bool directory)
    {
        var character = CurrentCharacter(member.Actor);
        var equipment = !directory && party.Started is not null ? [] : character?.Inventory.Items
            .Where(item => item.Position.List == InventoryListType.Equipment && item.Position.Index is >= 0 and <= 12)
            .OrderBy(item => item.Position.Index)
            .Select(item => (checked((uint)item.Position.Index), checked((uint)item.Core.ItemId))).ToArray() ?? [];
        return new(member.Actor.Character, CharacterName.Encoding.GetBytes(member.Actor.Name), member.Squad,
            character?.Job ?? 0, character?.GrowType ?? 0, character?.Level ?? 0, member.PreyPosition,
            PreyLocation(party, member.Actor, view, character), equipment);
    }

    public static byte[] Record(RaidParty party, bool enableLuke = false, GameConnectionContext? recipient = null)
    {
        var view = CombatSnapshot(party)?.View;
        return RaidPackets.UpdateRecord(party.Key, party.TitleBytes, party.Type, party.Leader,
            CharacterName.Encoding.GetBytes(party.LeaderName), Squads(party)?.GetValueOrDefault(party.Leader) ?? party.Members.Single(m => m.Actor.Character == party.Leader).Squad,
            DisplayState(party, view, recipient),
            checked((byte)(view?.Phase ?? party.Started?.Phase ?? 0)), CanStart(party, enableLuke), party.Guide, party.RecruitRoles,
            PreyPositions(party)?.GetValueOrDefault(party.Leader) ?? 0, PreyRetryDeadlines(party, view), LeaderProfile(party, view));
    }

    public static byte[] List(RaidParty party, bool enableLuke = false, GameConnectionContext? recipient = null)
    {
        var view = CombatSnapshot(party)?.View;
        return RaidPackets.RaidList(party.Key, party.TitleBytes, party.Type, party.Leader,
            CharacterName.Encoding.GetBytes(party.LeaderName), Squads(party)?.GetValueOrDefault(party.Leader) ?? party.Members.Single(m => m.Actor.Character == party.Leader).Squad,
            DisplayState(party, view, recipient),
            checked((byte)(view?.Phase ?? party.Started?.Phase ?? 0)), CanStart(party, enableLuke), party.Guide, party.RecruitRoles,
            PreyPositions(party)?.GetValueOrDefault(party.Leader) ?? 0, PreyRetryDeadlines(party, view), LeaderProfile(party, view));
    }

    internal static bool CanStart(RaidParty party, bool enableLuke = false) => (party.Type is 0 or 2 or 3 || party.Type == 1 && enableLuke) && party.Started is null &&
        party.Members.Length >= party.StartMinimum && party.Members.All(m => (party.Type == 2 || m.Squad != 0) && m.Actor.IsCurrent) &&
        (party is not { Type: 3, Guide: false } || party.Members.All(member => member.Squad is >= 1 and <= 3 &&
            member.PreyPosition / 10 == member.Squad && member.PreyPosition % 10 is >= 1 and <= 4) &&
            party.Members.Select(member => member.PreyPosition).Distinct().Count() == party.Members.Length);

    public static void Cost(GameConnectionContext context, RaidCostStatus[] rows, RaidActor recipient, Func<bool>? current = null) =>
        context.Sender.Post(0, (ushort)NotiPacketType.RAID_ENTRY_COST_INFO, RaidPackets.EntryCosts(rows), "raid_entry_cost_snapshot",
            () => recipient.IsCurrent && (current?.Invoke() ?? true));

    public static void Started(GameConnectionContext context, TownProjection town, RaidStartReceipt receipt, RaidActor recipient)
    {
        var party = receipt.Party;
        int index = Enumerable.Range(0, receipt.Reservations.Length).Single(i => receipt.Reservations[i].Actor.Character == recipient.Character);
        var character = receipt.Characters[index];
        bool moved = receipt.Reservations[index].Expected.Position != character.Position;
        bool Guard() => recipient.IsCurrent && recipient.Session.StartedRaid?.InstanceId == party.Started!.InstanceId &&
            (party.Type != (byte)RaidKind.Luke || recipient.Session.CanChangeTownParty &&
                recipient.Session.CanPublishRaid(recipient, party) && ReferenceEquals(recipient.Session.Selected, character) &&
                receipt.Battle is { } battle && recipient.Session.CanPublishRaidBattle(recipient, battle));
        bool ready = recipient.Owner.Execute(() =>
        {
            if (!Guard()) return false;
            // 清场先入队，其后的实际提交帧不因同次迁移递增发送epoch而丢弃。
            if (moved) town.QueueRaidDeparture(context, character, Guard);
            else town.RefreshRaidScope(context, recipient);
            return true;
        });
        if (!ready) return;
        var plan = receipt.Reservations[index].Inventory;
        context.Sender.Post(0, (ushort)(receipt.Resync ? NotiPacketType.ITEM_LIST : NotiPacketType.UPDATE_ITEM_LIST),
            receipt.Resync ? Builders.Inventory.InventoryPackets.Full(character.Inventory) :
                Builders.Inventory.InventoryPackets.Delta(character.Inventory, Game.Inventory.Models.InventoryListType.Main, plan.ChangedSlots.ToArray()),
            receipt.Resync ? "raid_start_inventory_resync" : "raid_start_cost_committed", Guard);
        context.Sender.Post(0, (ushort)NotiPacketType.RAID_MODIFY,
            Record(party, recipient: context), "raid_start_record", Guard);
        foreach (var notice in receipt.Squads.Where(n => ReferenceEquals(n.Recipient.Actor.Session, recipient.Session)))
        {
            var original = notice.Guard;
            PartyProjection.Notice(context, party.Type == (byte)RaidKind.Luke
                ? notice with { Guard = () => Guard() && (original?.Invoke() ?? true) } : notice);
        }
        var rows = receipt.Characters.Select(c => new RaidCostStatus(c.Id, 2, (short)Math.Min(short.MaxValue,
            c.Inventory.Items.Where(i => i.Position.List == Game.Inventory.Models.InventoryListType.Main &&
                i.Core.ItemId == receipt.Cost.ItemId).Sum(i => (long)i.Core.Count)))).ToArray();
        Cost(context, rows, recipient, party.Type == (byte)RaidKind.Luke ? Guard : null);
        // 594无载荷，先安装同分队普通Party；其后11/12按同一普通接收器幂等确认。
        if (party.Type != 3)
            context.Sender.Post(0, (ushort)(party.Type == 2 ? NotiPacketType.PREPARE_START_FIEND_WAR : NotiPacketType.PREPARE_START_RAID), [], "raid_prepare", Guard);
        recipient.Owner.Execute(() => { if (moved && Guard()) town.QueueRaidArrival(context, character, Guard); return true; });
        if (party.Type == 2 && receipt.Battle is { } fiendwarInitial && recipient.Session.CurrentRaidBattle(recipient) is { } fiendwarBattle)
        {
            context.Sender.Post(0, (ushort)NotiPacketType.START_FIEND_WAR, [], "fiendwar_started", Guard,
                () =>
                {
                    context.FiendwarTimers = context.FiendwarTimers.Clear();
                    context.ResetFiendwarFacilityDisplay();
                });
            RaidCombatProjection.PostFiendwarSnapshot(context, fiendwarBattle, fiendwarInitial,
                () => Guard() && recipient.Session.CanPublishRaidBattle(recipient, fiendwarInitial));
        }
        if (party.Type == (byte)RaidKind.Luke && receipt.Battle is { } initial &&
            recipient.Session.CurrentRaidBattle(recipient) is { } currentBattle)
            RaidCombatProjection.PostLukeSnapshot(context, currentBattle, initial, Guard, restore: true);
        if (party.Type == (byte)RaidKind.Prey && receipt.Battle is { } preyInitial &&
            recipient.Session.CurrentRaidBattle(recipient) is { } preyBattle)
        {
            RaidCombatProjection.PostPreySnapshot(context, preyBattle, preyInitial,
                () => Guard() && recipient.Session.CanPublishRaidBattle(recipient, preyInitial));
        }
        if (party.Type == (byte)RaidKind.Anton && receipt.Battle is { } antonInitial &&
            recipient.Session.CurrentRaidBattle(recipient) is { } antonBattle)
            RaidCombatProjection.PostAntonSnapshot(context, antonBattle, antonInitial,
                () => Guard() && recipient.Session.CanPublishRaidBattle(recipient, antonInitial));
        if (receipt.Battle is { } battle)
            RaidCombatProjection.PostState(context, battle, recipient, Guard, "raid_started_state");
        else context.Sender.Post(0, (ushort)NotiPacketType.RAID_STATE,
            receipt.Battle is { } anton ? RaidCombatPackets.State(anton) : RaidPackets.Started(party.Started!.Phase), "raid_started_state", Guard);
    }

    public static void Notice(GameConnectionContext context, RaidChange change, RaidActor recipient, bool enableLuke = false, TownProjection? town = null)
    {
        // 只把通知作为刷新触发；迟到的After不能重新安装已经退出或重建的团身份。
        if (recipient.IsCurrent && !(change.TownReturn is not null && change.Removed is { } returning &&
            ReferenceEquals(returning.Session, recipient.Session) && returning.Epoch == recipient.Epoch))
            town?.RefreshRaidScope(context, recipient);
        if (change.Removed is { } removed && ReferenceEquals(removed.Session, recipient.Session) && removed.Epoch == recipient.Epoch)
        {
            // 本人退出由Handler回复；强退通知不能在重建攻坚队后清掉新窗口。
            if (change.Kicked)
                context.Sender.Post(1, (ushort)CmdPacketType.LEAVE_RAID, [1, 1], "raid_kicked",
                    () => recipient.IsCurrent && !recipient.Session.HasCurrentRaid(recipient));
            if (change.TownReturn is { } receipt) town?.QueueStreetArrival(context, receipt);
            return;
        }
        if (change.After is not { } after) return;
        bool Guard() => recipient.Session.CanPublishRaid(recipient, after);
        if (change.StateMember is { } stateMember)
        {
            var member = after.Members.Single(row => row.Actor.Character == stateMember);
            context.Sender.Post(0, (ushort)NotiPacketType.RAID_MEMBER_CHANGE_STATE,
                RaidPackets.MemberState(stateMember, member.Inactive), "raid_member_activity", Guard);
            // 并发改变可使旧增量失效；最新完整快照保留其他成员已经提交的状态。
            States(context, after, recipient);
            return;
        }
        // 加入只由双账号提交结束后的招募处理器发布；清理/继任不在owner锁内读取其它成员。
        if (after.Members.Length > change.Before.Members.Length)
        {
            bool existing = change.Before.Members.Any(m => ReferenceEquals(m.Actor.Session, recipient.Session) && m.Actor.Epoch == recipient.Epoch);
            foreach (var member in after.Members.Where(m => !ReferenceEquals(m.Actor.Session, recipient.Session) &&
                (!existing || !change.Before.Members.Any(old => ReferenceEquals(old.Actor.Session, m.Actor.Session) && old.Actor.Epoch == m.Actor.Epoch))))
                if (member.Actor.Session.PublicCharacter(member.Actor.Character) is { } identity)
                    context.Sender.Post(0, (ushort)NotiPacketType.USERINFO,
                        TownPackets.Actor(identity.Character, identity.PvpGrade, identity.Channel, adventureName: identity.AdventureName,
                            premiumPcRoom: identity.PremiumPcRoom, returningAdventurerType: identity.ReturningAdventurerType, marriage: context.MarriageAppearance), "raid_member_actor",
                        // 编队可使旧成员快照失效，但仍在同团的角色身份不能一起丢弃。
                        () => recipient.Session.HasRaidKey(recipient, after.Key) &&
                            member.Actor.Session.HasRaidKey(member.Actor, after.Key) && identity.IsCurrent());
        }
        if (change.CreatedOnAccept)
        {
            PostCreated(context, after, recipient, enableLuke);
            States(context, after, recipient);
            return;
        }
        // 只入原连接的有界发送队列，慢接收者不阻塞提交者或其它成员。
        context.Sender.Post(0, (ushort)NotiPacketType.RAID_LIST, List(after, enableLuke, context), "raid_member_record", Guard);
        context.Sender.Post(0, (ushort)NotiPacketType.RAID_MODIFY, Record(after, enableLuke, context), "raid_member_record_updated", Guard);
        var view = CombatSnapshot(after)?.View;
        context.Sender.Post(0, (ushort)NotiPacketType.RAID_MODIFY,
            RaidPackets.OpenWithSquads(after.Key, Members(after), ClearCounts(after), PreyPositions(after),
                PreyRetryDeadlines(after, view), Profiles(after, view)), "raid_members_updated", Guard);
        // 每次最新名册变更携带完整状态，避免并发改名/入团淘汰先前状态增量后留下旧显示。
        States(context, after, recipient);
    }

    // 825 只补活动状态。按原团和本次成员资格取最新招募快照，允许改名、编队，拒绝离团重入和开战。
    static RaidParty? Recruiting(RaidParty original, RaidActor recipient) =>
        recipient.Session.CaptureRaidRoster(recipient) is { Started: null } latest &&
        ReferenceEquals(original.TownIdentity, latest.TownIdentity) && original.TownIdentity.IsCurrent &&
        original.Members.Single(m => m.Actor == recipient).TownPublication.IsCurrent ? latest : null;

    // 53B 固定段、变长名字、最多 13 件外观。首份名册必须在实际写出后才能确认建团。
    const int MemberBudget = 53 + RaidPackets.TextLimit + 13 * 8;
    const int RecordBudget = 8 + 24 + RaidPackets.TextLimit + MemberBudget;

    static void PostCreated(GameConnectionContext context, RaidParty party, RaidActor recipient, bool enableLuke)
    {
        int written = 0;
        void Post(NotiPacketType opcode, int budget, string action, Func<RaidParty, byte[]> build) =>
            context.Sender.PostPrepared(0, (ushort)opcode, budget,
                () => Recruiting(party, recipient) is { } latest ? build(latest) : null, action,
                () => recipient.IsCurrent, allowShorter: true, written: () => written++);
        Post(NotiPacketType.RAID_LIST, RecordBudget, "raid_member_record", p => List(p, enableLuke, context));
        Post(NotiPacketType.RAID_MODIFY, RecordBudget, "raid_member_record_updated", p => Record(p, enableLuke, context));
        Post(NotiPacketType.RAID_MODIFY, 9 + party.Capacity * MemberBudget, "raid_members_updated", p =>
            RaidPackets.OpenWithSquads(p.Key, Members(p), preyPositions: PreyPositions(p), profiles: Profiles(p, null)));
        if (party.Leader == recipient.Character)
            context.Sender.Post(1, (ushort)CmdPacketType.CREATE_RAID, RaidPackets.CreateSuccess(party.Key), "raid_created_on_accept",
                () => written == 3 && Recruiting(party, recipient) is not null);
    }

    // 1361 mode2 替换现有成员资料，不像 591/op3 重新开窗。
    internal static void PublishWaitingLocations(RaidParty party)
    {
        var locations = PreyLocations(party, null)!;
        byte[]? Prepare(RaidActor actor)
        {
            if (Recruiting(party, actor) is not { } latest || latest.Members.Length != party.Members.Length ||
                !party.Members.All(m => m.Actor.IsCurrent && m.TownPublication.IsCurrent)) return null;
            var profiles = Profiles(latest, null);
            if (profiles.Any(p => p.Value.PreyLocation != locations[p.Key])) return null;
            return RaidPackets.Information(2, latest.Key, latest.TitleBytes, latest.Type, latest.Leader, profiles[latest.Leader].Name,
                Members(latest), guide: latest.Guide, recruitRoles: latest.RecruitRoles, preyPositions: PreyPositions(latest), profiles: profiles);
        }
        foreach (var member in party.Members)
        {
            var actor = member.Actor;
            actor.Session.PreyWaitingLocationsArrived?.Invoke(RecordBudget + party.Members.Length * MemberBudget, () => Prepare(actor));
        }
    }

    internal static void States(GameConnectionContext context, RaidParty party, RaidActor recipient) =>
        context.Sender.Post(0, (ushort)NotiPacketType.RAID_MEMBERS_STATE, RaidPackets.MemberStates(party), "raid_member_activity_snapshot",
            () => recipient.Session.CanPublishRaid(recipient, party));

    public static void Peer(GameConnectionContext context, RaidActor recipient, RaidActor peer, uint peerId, bool invite, Func<bool>? pending)
    {
        if (peer.Session.PublicCharacter(peer.Character) is not { } identity) return;
        bool Guard() => recipient.IsCurrent && peer.IsCurrent && recipient.Session.CanChangeTownParty && peer.Session.CanChangeTownParty &&
            (pending?.Invoke() ?? true);
        context.Sender.Post(0, (ushort)NotiPacketType.USERINFO,
            TownPackets.Actor(identity.Character, identity.PvpGrade, identity.Channel, adventureName: identity.AdventureName,
                premiumPcRoom: identity.PremiumPcRoom, returningAdventurerType: identity.ReturningAdventurerType, marriage: context.MarriageAppearance), "raid_peer_actor", Guard);
        context.Sender.Post(0, (ushort)(invite ? NotiPacketType.REQUEST_PEER : NotiPacketType.RESPONSE_PEER),
            RaidPackets.Peer(peer.Character, peerId, invite), "raid_peer", Guard);
    }
}
