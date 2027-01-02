using System.Buffers.Binary;
using System.Net;
using DfoServer.Game.Accounts;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Party;
using DfoServer.Game.Raids;
using DfoServer.Game.Session;
using DfoServer.Network;
using DfoServer.Network.Builders;
using DfoServer.Network.Handlers;
using DfoServer.Network.Projection;
using DfoServer.Network.Protocol;
using DfoServer.Network.Relay;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

internal static partial class AntonRaidRejoinPresentationTests
{
    // 真实泵的 sent 回调位于 Stream.WriteAsync 返回之后、下一帧复核之前。只阻塞 B，不占 owner 或 Commands。
    static async Task VerifyReturnAsync(string scenario, AccountOwners owners, RaidActor[] actors, PartyService parties,
        DungeonHandler handler, GameCommandRegistry commands, uint key, PartyUdpRelay? relay, Func<PartyDungeonNotice[]> enter)
    {
        var limit = TimeSpan.FromSeconds(5);
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var frames = actors.Select(_ => new List<WirePacket>()).ToArray();
        var contexts = new List<GameConnectionContext>();
        var stops = actors.Select(_ => new CancellationTokenSource(TimeSpan.FromSeconds(30))).ToArray();
        var outputs = actors.Select(_ => new MemoryStream()).ToArray();
        bool closed = false;
        string? hold = null;
        var a = actors[0].Session; var b = actors[1].Session;
        var party = parties.Current(a)!;
        Guid instance = a.NativeStartedRaid!.InstanceId;
        void Connect(int i)
        {
            var actor = actors[i]; var session = actor.Session;
            var sender = new GameConnectionSender(actor.Owner, outputs[i], stops[i], 0, (kind, op, _, body, action) =>
            {
                frames[i].Add(new(kind, op, body.ToArray()));
                if (i == 1 && action == Volatile.Read(ref hold) && paused.TrySetResult() && !release.Wait(limit))
                    throw new TimeoutException("回营写泵屏障超时：" + scenario);
            });
            var ctx = new GameConnectionContext(new(400 + i, IPAddress.Parse($"127.0.0.{i + 1}"), outputs[i], stops[i]),
                actor.Owner, session, sender) { PartyRelay = relay, PartyPublished = parties.IsPublished };
            contexts.Add(ctx);
            session.ReadRaidSquads = parties.DisplaySquads;
            session.PartyNoticeArrived = n => PartyProjection.Notice(ctx, n);
            handler.PreparePartyContext(ctx);
        }
        async Task Send(int who, ushort op, byte[] data) => That(await commands.DispatchAsync(contexts[who],
            new Packet(1, op, data)).WaitAsync(limit) == CommandResult.Handled, $"{scenario} CMD{op} 在门禁内不等待对端写泵");
        Task Drain() => Task.WhenAll(contexts.Select(c => c.Sender.DrainAsync())).WaitAsync(limit);
        async Task Pause(string action)
        {
            Volatile.Write(ref hold, action);
            contexts[1].Sender.Post(1, 1347, [1], action);
            await paused.Task.WaitAsync(limit);
        }
        try
        {
            for (int i = 0; i < actors.Length; i++) Connect(i);
            if (scenario == "qmode")
            {
                var ctx = contexts[1];
                void Push() => RaidProjection.PostFormation(ctx, actors[1], instance);
                Push(); await Drain();
                var baseline = frames[1].Single().Body;
                That(RaidPanelTests.ReadSquads(baseline)[actors[1].Character] == 1, "初始A已显示");
                // 保留实际名册变化，刻意推迟广播，先让主动的局部查询写成。
                That(parties.Leave(b).Accepted, "B退小队");
                hold = "raid_information";
                await Send(1, 1361, Build(w => { w.Write((byte)1); w.Write(key); }));
                await paused.Task.WaitAsync(limit);
                That(RaidPanelTests.ReadSquads(frames[1].Last().Body)[actors[1].Character] == 0 &&
                    ctx.RaidRosterDisplay!.SequenceEqual(baseline), "局部查询写后回调前不能推进基线");
                That(parties.Invite(a, b, 0).Accepted && parties.Respond(b, actors[0].Character, 0, true).Accepted, "原队复组为A");
                Push(); release.Set(); await Drain(); Push(); await Drain();
                That(frames[1].Select(p => p.Opcode).SequenceEqual(new ushort[] { 1361, 1361, 1361 }) &&
                    frames[1][1].Body[1] == 1 && frames[1][2].Body.SequenceEqual(baseline), "A→B→A恢复且重复静默，不开窗");
                await Send(1, 1361, Build(w => { w.Write((byte)0); w.Write(key); })); await Drain();
                That(ctx.RaidRosterDisplay is null, "mode0记录块实际写出后完整基线失效");
                Push(); Push(); await Drain();
                That(frames[1].Count == 5 && frames[1][4].Body.SequenceEqual(baseline), "mode0后恢复一次");
                return;
            }
            using var first = PartyUdpRelayTests.OpenClient();
            using var second = PartyUdpRelayTests.OpenClient(contexts[1].Peer);
            ushort[] ports = [PartyUdpRelayTests.ClientPort(first), PartyUdpRelayTests.ClientPort(second), 31729];
            Task Report(int i) => Send(i, 2, Build(w =>
            {
                w.Write((byte)5); w.Write(0x0100007fu); w.Write(0x0100007fu); w.Write(ports[i]); w.Write(512u);
            }));
            for (int i = 0; i < (scenario is "qlate" or "qover" ? 2 : actors.Length); ++i) await Report(i);
            await Send(0, 15, BitConverter.GetBytes(210u)); await Drain();
            That(enter().Length == actors.Length, "发送泵夹具沿正式选择进入原Run");
            var run = a.PartyDungeon!;
            foreach (var actor in actors) run.CompleteLoading(actor.Session);
            That(contexts.All(c => ReferenceEquals(c.WrittenPartyRoster?.Members, party.Members)), "真实选图名册已写成");
            foreach (var list in frames) list.Clear();
            if (scenario == "qstale")
            {
                var member = party.Members.Single(m => m.Actor.Session == b);
                That(!b.MatchesRaidReturn(run.Id, party, member, new(party.Id, party.Members, party.Leader, party.Revision)) &&
                    !b.MatchesRaidReturn(run.Id, party, member, party with { Members = [member with { Slot = 3 }] }), "同号新门或错槽不借原Run");
                parties.Detach(b);
                That(run.ReturnRaidSquad(a, parties, true).Length == 0 && actors.All(x => x.Session.PartyDungeon == run),
                    "原Run仍在但当前小队已无该成员，整队拒绝不部分回营");
                return;
            }
            if (relay is not null)
            {
                var c = actors[2].Session;
                void Route(string expected) => That(relay.AutoRoute(party.Id, a, b).Route == expected, scenario + " A/B " + expected);
                Route("l1"); relay.AutoNativeWritten(party.Id, a, b)!();
                if (scenario is "qlate" or "qover")
                {
                    if (scenario == "qover") hold = "party_endpoints_after_roster";
                    await Send(0, 72, [1, 2]);
                    if (hold is null) await Drain(); else await paused.Task.WaitAsync(limit);
                    Route("l1");
                    await Report(2); release.Set(); await Drain();
                    That(contexts.All(ctx => ctx.WrittenPartyRoster?.CampVisit == ctx.Session.TownVisit) &&
                        frames.All(list => list.Count(p => p.Opcode == 26) == 1 && list.Count(p => p.Opcode == 153) == 1),
                        "迟报或在第二条11后换路由，都只完成一次恢复");
                    That(relay.AutoRoute(party.Id, a, c).Route == "l1" && relay.AutoRoute(party.Id, b, c).Route == "l1", "迟报者健康边仍直连");
                }
                else
                {
                    await Send(0, 42, []); await Send(1, 42, []); await Drain(); Route("l1");
                    // 复用连接清理的顺序：先忘记传输连接，再摘 Run，最后从队伍目录删除。
                    relay.Forget(c);
                    await PartyDungeonProjection.DetachAsync(contexts[2]); parties.Detach(c); c.End(); await Drain();
                    That(relay.AutoRouteCounts == (1, 2, 2), "C断线摘除后仅留A/B双向入口");
                }
                Route("l2");
                ushort Port(int recipient, int peer)
                {
                    var body = frames[recipient].Last(p => p is { Kind: 0, Opcode: 11 }).Body;
                    int at = Enumerable.Range(0, body[0]).Select(i => 1 + i * 22).Single(i => U16(body, i) == actors[peer].Character);
                    return BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(at + 10));
                }
                var before = (Port(1, 0), Port(0, 1), relay.AutoRoute(party.Id, a, b).Generation);
                await PartyUdpRelayTests.ExchangeAsync(first, second, before.Item1, before.Item2);
                await Report(0); await Report(1); await Drain();
                That(before == (Port(1, 0), Port(0, 1), relay.AutoRoute(party.Id, a, b).Generation), "重复上报不重建端口或改变路由代次");
                await PartyUdpRelayTests.ExchangeAsync(first, second, before.Item1, before.Item2, 37);
                foreach (var actor in actors) parties.Detach(actor.Session);
                That(relay.AutoRouteCounts == (0, 0, 0), "离队不残留Auto组、对、入口");
                return;
            }
            hold = scenario switch { "q121a" => "party_result_town", "q121b" => "party_endpoints", "q121c" => "party_info", "q121d" => "party_endpoints_after_roster", _ => "before" };
            if (hold == "before") await Pause(hold);
            await Send(0, 72, [1, 2]);
            await paused.Task.WaitAsync(limit); await contexts[0].Sender.DrainAsync().WaitAsync(limit);
            That(frames[0].Count(p => p.Opcode == 24) == 1, "队长已实际回营");
            if (scenario is "qswap" or "qoff" or "qclose")
            {
                if (scenario == "qswap") owners.Acquire(actors[1].Owner.Account, () => { }).Dispose();
                if (scenario == "qoff") b.ReturnToRoster();
                if (scenario == "qclose") stops[1].Cancel();
                release.Set();
                if (scenario == "qoff") await Drain();
                else { await contexts[1].Sender.DisposeAsync(); closed = true; }
                That(frames[1].All(p => p.Opcode is not (72 or 3 or 24)), "旧连接或旧选角不写回营帧：" + scenario);
                return;
            }
            if (scenario == "q15") await Send(0, 15, BitConverter.GetBytes(210u));
            else
            {
                That(contexts[1].WrittenPartyRoster?.CampVisit is null && contexts[0].WrittenPartyRoster?.CampVisit == a.TownVisit,
                    "四个中途屏障均未冒认慢端已写完营地名册");
                await Send(0, 121, [1]);
            }
            release.Set(); await Drain();
            var slow = frames[1];
            int[] trip = slow.Where(p => p.Opcode is 72 or 24 || p.Opcode == 3 && p.Body is [1, _, _, 0] && U16(p.Body, 1) == actors[1].Character)
                .Select(p => (int)p.Opcode).ToArray();
            That(trip.SequenceEqual([72, 3, 24]), "慢队员上一行程三帧恰一次且按序写成");
            if (scenario == "q15")
            {
                That(b.Phase == SessionPhase.MapSelect && slow.FindIndex(p => p.Opcode == 15) > slow.FindIndex(p => p.Opcode == 24) &&
                    slow.FindIndex(p => p.Opcode == 27) > slow.FindIndex(p => p.Opcode == 15), "下一轮选图不能越过回营24");
                return;
            }
            var latest = parties.Current(a)!;
            That(latest.Leader == 1 && ReferenceEquals(latest.Members, party.Members), "真实121复用成员数组");
            var expected = PartyPackets.Information(latest.Id, actors[0].Channel.ServerIndex, checked((byte)actors[0].Channel.Number),
                latest.Members.Select(m => (m.Slot, m.Actor.Character.Id)).ToArray(), 1, false, latest.Settings);
            int last = slow.FindLastIndex(p => p.Opcode == 9);
            That(last >= 3 && slow.Skip(last - 3).Select(p => (int)p.Opcode).SequenceEqual([2, 2, 11, 9, 11, 26, 153]) &&
                slow.Count(p => p.Opcode == 9 && p.Body.SequenceEqual(expected)) == 1 && slow[last].Body.SequenceEqual(expected) &&
                U16(slow[last - 3].Body, 121) == actors[0].Character && U16(slow[last - 2].Body, 121) == actors[1].Character &&
                slow[last - 1].Body.SequenceEqual(slow[last + 1].Body) && slow.Single(p => p.Opcode == 26).Body is [1] &&
                slow[last + 3].Body.SequenceEqual(PartyProjection.Realtime(latest)) &&
                frames[0].Last(p => p.Opcode == 26).Body is [1] && frames[0].Count(p => p.Opcode == 2) == 2 &&
                contexts.All(ctx => ctx.WrittenPartyRoster?.CampVisit == ctx.Session.TownVisit), "仅慢端接管完整名册、端点与新主机：" + scenario);
        }
        finally
        {
            release.Set();
            foreach (var ctx in contexts)
            {
                if (ctx.LukePhaseExit is not null) await ctx.LukePhaseExit.DisposeAsync();
                if (ctx.Id != 401 || !closed) await ctx.Sender.DisposeAsync();
            }
            foreach (var stream in outputs) stream.Dispose();
            foreach (var stop in stops) stop.Dispose();
        }
    }
}
