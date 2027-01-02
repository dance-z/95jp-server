// 定级：一级（端点发布、旧边续用及写泵回执验证）。
using System.Net;
using System.Net.Sockets;
using DfoServer.Game.Party;
using DfoServer.Network;
using DfoServer.Network.Parsers;
using DfoServer.Network.Relay;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class PartyUdpRelayTests
{
    internal static async Task RunAutoAsync()
    {
        int before = Count;
        var clock = new TestClock();
        var local = IPAddress.Loopback;
        var remote = IPAddress.Parse("127.0.0.2");
        var advertise = IPAddress.Parse("127.0.0.10");
        await using var relay = new PartyUdpRelay(local, advertise, new int[4], clock, auto: true);
        relay.Start();
        using var aUdp = OpenClient(local);
        using var dUdp = OpenClient(remote);
        using var eUdp = OpenClient(remote);
        var a = new UdpRelayParticipant(new object(), 11, 1, () => true, "account-a");
        var b = new UdpRelayParticipant(new object(), 12, 1, () => true, "account-b");
        var c = new UdpRelayParticipant(new object(), 13, 1, () => true, "account-c");
        var d = new UdpRelayParticipant(new object(), 14, 1, () => true, "account-d");
        var e = new UdpRelayParticipant(new object(), 15, 1, () => true, "account-e");
        var f = new UdpRelayParticipant(new object(), 16, 1, () => true, "account-f");
        relay.Observe(a.Session, local, 31720);
        relay.Observe(b.Session, local, ClientPort(aUdp)); // L1 的上报端口恰好等于 A 的 NAT 源端口。
        relay.Observe(d.Session, remote, 31720);
        relay.Observe(e.Session, remote, 31720);
        relay.Observe(f.Session, remote, 31720);

        UdpRelayParticipant[] roster = [];
        void Set(params UdpRelayParticipant[] next)
        {
            roster = next;
            relay.SetAutoRoster(1, roster);
        }
        bool cReported = false;
        PartyEndpointRow[] Rows() => roster.Where(p => p.Actor != c.Actor || cReported).Select(p =>
            new PartyEndpointRow(p.Actor, new(5, 1, 2, 31720, 512), (uint)(p.Actor * 123))).ToArray();
        PartyEndpointRow[] Project(UdpRelayParticipant recipient, bool write = true)
        {
            var rows = relay.RewriteAuto(1, 0, recipient.Session, roster.Select(p => p.Identity).ToArray(), Rows(), out var completed, out _)!;
            if (write) completed?.Invoke();
            return rows;
        }
        ushort Port(PartyEndpointRow[] rows, UdpRelayParticipant participant) => rows.Single(row => row.Actor == participant.Actor).Endpoint.Port;

        Set(a, d);
        That(Project(a).SequenceEqual(Rows()) && relay.AutoRoute(1, a.Session, d.Session).Route == "partial" &&
            relay.AutoNativeWritten(1, a.Session, d.Session) is null, "首次直连原样发布，单侧写出不归因");
        That(Project(d).SequenceEqual(Rows()) && relay.AutoRoute(1, a.Session, d.Session).Route == "l1", "双侧原端点写出");
        That(relay.NeedsAutoNativeSample(a.Session, d.Session), "双侧已发布的 Auto 边需要首个战斗样本");
        var failed = relay.AutoNativeWritten(1, a.Session, d.Session)!;
        using var tcp = new MemoryStream();
        using var stop = new CancellationTokenSource();
        await using var pump = new NativeConnectionSender(new(1, local, tcp, stop), stop.Token, stop.Cancel);
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        That(pump.Post(new byte[13], () => false, failed), "队列接收随后作废的战斗帧");
        That(pump.Post(new byte[13], () => true, () => written.SetResult()), "后续真实写泵屏障入队");
        await written.Task.WaitAsync(TimeSpan.FromSeconds(3));
        That(tcp.Length == 13 && relay.AutoHint(1, a.Session) is null, "过期帧未写出也未进入失败缓存");

        byte[] punch = [2, 0xe0, 0x2e, 0, 0, 2, 0, 0, 0, 3, 0, 0, 0, 4, 0, 0, 0, 5, 0, 0, 0, 14, 0];
        That(PartyRequests.TryPunchResult(punch, out var result) && result == new PartyRequests.PunchResult(2, 12000, 2, 3, 4, 5, 14) &&
            !PartyRequests.TryPunchResult(punch[..^1], out _) && !PartyRequests.TryPunchResult([.. punch, 0], out _), "968 严格解析 23 字节全部字段");
        Set();
        Set(a = a with { Epoch = 2 }, d = d with { Epoch = 2 });
        failed(); // 旧代次的回调即使迟到也不能影响新边。
        That(Project(a).SequenceEqual(Rows()) && Project(d).SequenceEqual(Rows()) && relay.AutoHint(1, a.Session) is null,
            "相同 Actor 重组不继承旧尝试结果，968 不承担失败判定");
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        That(pump.Post(new byte[13], () => true, () =>
        {
            relay.AutoNativeWritten(1, a.Session, d.Session, (a.Identity, 3, false))!();
            committed.SetResult();
        }), "有效战斗帧经写泵保存样本");
        await committed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        That(!relay.NeedsAutoNativeSample(a.Session, d.Session) && !relay.NeedsAutoNativeSample(d.Session, a.Session),
            "Auto 首次写出后双向均跳过重采样");
        That(relay.ReturnHint(a.Session, a.SelectionEpoch, 3, null, a.Epoch + 1) is null, "普通队主动退出不继承原提示");
        var hint = relay.AutoHint(1, a.Session);
        That(hint is { } shown && shown.Current(), "对可改善边生成重组提示");
        hint!.Value.Written();
        That(relay.AutoHint(1, a.Session) is null, "实际写完后同一代次不重复提醒");
        clock.Advance(TimeSpan.FromHours(4));
        That(relay.AutoNativeWritten(1, d.Session, a.Session) is null, "同尝试反向战斗帧不续期");

        Set();
        Set(a = a with { Epoch = 3 }, b, d);
        var partial = relay.RewriteAuto(1, 0, a.Session, roster.Select(p => p.Identity).ToArray(),
            Rows().Where(r => r.Actor != d.Actor).ToArray(), out var incomplete, out _);
        incomplete?.Invoke();
        That(partial is { Length: 2 } && partial.All(r => r.Endpoint.Port == 31720), "缺端点不预占失败对的直连决定");
        var forA = Project(a);
        var forD = Project(d);
        ushort aPort = Port(forD, a), dPort = Port(forA, d);
        That(aPort != dPort && relay.PortNumbers.Contains(aPort) && relay.PortNumbers.Contains(dPort) &&
            Project(b).SequenceEqual(Rows()) && Port(forA, b) == 31720, "只让 A↔D 中继，同公网 B 保留直连");
        await ExchangeAsync(aUdp, dUdp, aPort, dPort);
        Set(a, b, c, d);
        var staleRoster = roster.Select(p => p.Identity).ToArray();
        var staleRows = Rows();
        Set(a, b, d);
        That(relay.RewriteAuto(1, 0, a.Session, staleRoster, staleRows, out var staleAck, out var staleGuard) is null &&
            staleAck is null && staleGuard is null && Port(Project(a), d) == dPort, "迟到的旧名册跳过投影，幸存边仍保留 L2");
        Set(a, b, c, d);
        That(Port(Project(a), d) == dPort && Port(Project(d), a) == aPort, "新增缺端点的 C，原 L2 决策不重算");
        await ExchangeAsync(aUdp, dUdp, aPort, dPort, 32);
        That(Project(b).SequenceEqual(Rows()), "缺 C 端点不改其他 L1 行");
        relay.Observe(c.Session, IPAddress.Parse("127.0.0.3"), 31720);
        cReported = true;
        relay.SetAutoRoster(1, roster);
        foreach (var recipient in roster)
        {
            var original = Rows();
            var projected = Project(recipient);
            for (int i = 0; i < original.Length; i++)
            {
                if (recipient.Actor == a.Actor && original[i].Actor == d.Actor)
                    That(projected[i].Endpoint.Port == dPort, "A→D 保留原分配");
                else if (recipient.Actor == d.Actor && original[i].Actor == a.Actor)
                    That(projected[i].Endpoint.Port == aPort, "D→A 保留原分配");
                else That(projected[i] == original[i], "完整四人名册中其余五对保持原端点");
            }
        }
        That(relay.AutoRoute(1, a.Session, d.Session).Route == "l2", "选图补发读取同一 L2 结果");
        relay.AutoNativeWritten(1, a.Session, d.Session)!();
        Set();
        Set(a, d = d with { Epoch = 4 });
        aPort = Port(Project(d), a);
        dPort = Port(Project(a), d);
        await ExchangeAsync(aUdp, dUdp, aPort, dPort, 48);

        clock.Advance(TimeSpan.FromHours(2));
        Set();
        Set(a, d, e);
        That(Project(a).SequenceEqual(Rows()), "TTL 到期且 L2 落 TCP 未续期，重组回 L1");
        Project(d);
        Project(e);
        relay.AutoNativeWritten(1, a.Session, e.Session)!();
        Set();
        Set(b, e);
        Project(b); Project(e);
        relay.AutoNativeWritten(1, b.Session, e.Session)!(); // 有独立的第二条坏边，仍不能升级账号策略。
        Set();
        Set(a, f);
        That(Project(a).SequenceEqual(Rows()), "同账号邻接另一坏边时，未命中的新对仍走 L1");

        Set();
        Set(a, d);
        Project(a); Project(d);
        relay.AutoNativeWritten(1, a.Session, d.Session)!();
        Set();
        Set(a, d);
        aPort = Port(Project(d), a); dPort = Port(Project(a), d);
        await ExchangeAsync(aUdp, dUdp, aPort, dPort, 56);
        Set(a, e);
        ushort newAPort = Port(Project(e), a), ePort = Port(Project(a), e);
        That(newAPort != aPort && ePort != dPort, "换对端后为两个方向避开同公网旧入口");
        using var freshA = OpenClient();
        await ExchangeAsync(freshA, eUdp, newAPort, ePort, 64);
        Send(dUdp, aPort, 79);
        Send(aUdp, dPort, 80);
        await ExpectNoPacketAsync(freshA);
        await ExpectNoPacketAsync(eUdp);
        using var arenaFirst = OpenClient();
        using var arenaSecond = OpenClient(remote);
        var arenaA = new UdpRelayParticipant(new object(), 21, 1, () => true);
        var arenaB = new UdpRelayParticipant(new object(), 22, 1, () => true);
        relay.Observe(arenaA.Session, local, ClientPort(arenaFirst));
        relay.Observe(arenaB.Session, remote, ClientPort(arenaSecond));
        var arena = UdpRelayGroup.Arena(Guid.NewGuid());
        var match = Guid.NewGuid();
        relay.SetRoster(arena, match, [arenaA, arenaB]);
        var arenaPorts = relay.Rewrite(arena, [new(21, new(5, 1, 2, 31720, 512), 0), new(22, new(5, 1, 2, 31720, 512), 0)], match);
        That(arenaPorts.All(row => row.Endpoint.Port != 31720), "Arena 沿用独立旧式改写与端点学习");
        await ExchangeAsync(arenaFirst, arenaSecond, arenaPorts[0].Endpoint.Port, arenaPorts[1].Endpoint.Port);
        PartyUdpRelay.AnswerMode(relay, "party-relay off");
        relay.SetPartyRoster(4, [a, f]);
        That(!relay.NeedsAutoNativeSample(a.Session, f.Session), "Off 队伍短路 Auto 采样");
        foreach (bool legacyArena in new[] { false, true })
        {
            await RetiredLegacyIngressAsync(legacyArena, learned: true);
            await RetiredLegacyIngressAsync(legacyArena, learned: false);
        }
        foreach (bool sameIp in new[] { false, true }) await ArenaAndAutoAsync(sameIp);
        await LegacyRecipientMissingEndpointAsync();
        await AutoSelectionEpochAsync();
        foreach (string layout in new[] { "AABB", "ABCD", "AABC", "AAB" })
            await AutoSharedPoolAsync(layout);
        Console.WriteLine($"PASS {Count - before} party relay Auto assertions");
    }

    static async Task AutoSharedPoolAsync(string layout)
    {
        var clock = new TestClock();
        await using var relay = new PartyUdpRelay(IPAddress.Loopback, IPAddress.Parse("127.0.0.10"), new int[4], clock, auto: true);
        relay.Start();
        var addresses = layout.Select(network => IPAddress.Parse($"127.0.0.{network - 'A' + 1}")).ToArray();
        var sockets = addresses.Select(OpenClient).ToArray();
        var roster = addresses.Select((address, i) => Participant(address, 61 + i, sockets[i])).ToArray();
        try
        {
            SeedFailures(1, roster);
            var rows = Publish(1, roster);
            var directions = (from source in Enumerable.Range(0, roster.Length)
                              from target in Enumerable.Range(0, roster.Length)
                              where source != target && !addresses[source].Equals(addresses[target])
                              select (Source: source, Target: target, Port: rows[source][target].Endpoint.Port)).ToArray();
            That(directions.All(d => relay.PortNumbers.Contains(d.Port) && rows[d.Target][d.Source].Endpoint.Port != d.Port) &&
                directions.Select(d => (addresses[d.Source], d.Port)).Distinct().Count() == directions.Length,
                $"{layout} 的所有跨网方向有独立入口，同一边两端端口不同");
            for (int source = 0; source < roster.Length; source++)
                for (int target = source + 1; target < roster.Length; target++)
                {
                    bool shared = addresses[source].Equals(addresses[target]);
                    That(relay.AutoRoute(1, roster[source].Session, roster[target].Session).Route == (shared ? "l1" : "l2") &&
                        (!shared || rows[source][target].Endpoint.Port == 31720 && rows[target][source].Endpoint.Port == 31720),
                        $"{layout} 的 {source}↔{target} 双端按公网地址规划");
                }

            // 并行打洞，逐接收端核对数据和回包源端口。
            byte Tag(int source, int target) => checked((byte)(128 + source * roster.Length + target));
            await Task.WhenAll(sockets.Select((socket, target) => ReceiveAllAsync(socket, target)));
            await Task.WhenAll(sockets.Select((socket, target) => ReceiveAllAsync(socket, target, drain: true)));

            if (layout == "AABB")
            {
                var otherA = IPAddress.Parse("127.0.0.3");
                var otherB = IPAddress.Parse("127.0.0.4");
                using var otherFirst = OpenClient(otherA);
                using var otherSecond = OpenClient(otherB);
                UdpRelayParticipant[] otherRoster = [Participant(otherA, 71, otherFirst), Participant(otherB, 72, otherSecond)];
                SeedFailures(2, otherRoster);
                var otherRows = Publish(2, otherRoster);
                That(relay.AutoRoute(2, otherRoster[0].Session, otherRoster[1].Session).Route == "l2" &&
                    directions.Any(d => d.Port == otherRows[0][1].Endpoint.Port),
                    "AABB 占满其公网 IP 的入口时，另一队仍可复用相同端口");
                await ExchangeAsync(otherFirst, otherSecond, otherRows[1][0].Endpoint.Port, otherRows[0][1].Endpoint.Port);

                relay.SetAutoRoster(1, []);
                clock.Advance(TimeSpan.FromSeconds(1));
                var rejoined = Publish(1, roster.Select(member => member with { Epoch = 2 }).ToArray());
                That(rejoined.Zip(rows).All(pair => pair.First.SequenceEqual(pair.Second)), "AABB 原会话原对在冷却期间复用全部入口");
                relay.SetAutoRoster(1, []);
                using var replacementSocket = OpenClient(addresses[0]);
                var replacement = roster[0] with { Session = new object() };
                relay.Observe(replacement.Session, addresses[0], ClientPort(replacementSocket));
                Publish(1, [replacement, roster[2]]);
                That(relay.AutoRoute(1, replacement.Session, roster[2].Session).Route == "l1", "新会话无法占用仍在冷却的旧入口");
                Send(sockets[0], rows[0][2].Endpoint.Port, 79);
                Send(sockets[2], rows[2][0].Endpoint.Port, 80);
                await Task.WhenAll(sockets.Append(replacementSocket).Select(ExpectNoPacketAsync));
            }

            async Task ReceiveAllAsync(UdpClient socket, int target, bool drain = false)
            {
                var incoming = directions.Where(d => d.Target == target).ToArray();
                var expected = incoming.ToDictionary(d => Tag(d.Source, target), d => rows[target][d.Source].Endpoint.Port);
                var pending = expected.Keys.ToHashSet();
                using var deadline = new CancellationTokenSource(drain ? TimeSpan.FromMilliseconds(100) : TimeSpan.FromSeconds(2));
                while (drain || pending.Count != 0)
                {
                    if (!drain)
                        foreach (var d in incoming.Where(d => pending.Contains(Tag(d.Source, target))))
                            Send(sockets[d.Source], d.Port, Tag(d.Source, target));
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                    if (!drain) attempt.CancelAfter(30);
                    try
                    {
                        var packet = await socket.ReceiveAsync(attempt.Token);
                        That(packet.Buffer.Length == 1 && expected.TryGetValue(packet.Buffer[0], out ushort sourcePort) &&
                            sourcePort == packet.RemoteEndPoint.Port, $"{layout} 成员 {target} 只收到预期方向与端口的数据报");
                        pending.Remove(packet.Buffer[0]);
                    }
                    catch (OperationCanceledException) when (drain) { return; }
                    catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { }
                }
            }
        }
        finally
        {
            foreach (var socket in sockets) socket.Dispose();
        }

        UdpRelayParticipant Participant(IPAddress address, int actor, UdpClient socket)
        {
            var member = new UdpRelayParticipant(new object(), checked((ushort)actor), 1, () => true, $"pool-{actor}");
            relay.Observe(member.Session, address, ClientPort(socket));
            return member;
        }

        PartyEndpointRow[][] Publish(ushort id, UdpRelayParticipant[] members)
        {
            relay.SetAutoRoster(id, members);
            var identities = members.Select(member => member.Identity).ToArray();
            return members.Select(recipient =>
            {
                var original = members.Select(member => new PartyEndpointRow(member.Actor, new(5, 1, 2, 31720, 512), 0)).ToArray();
                var projected = relay.RewriteAuto(id, 0, recipient.Session, identities, original, out var written, out _)!;
                written?.Invoke();
                return projected;
            }).ToArray();
        }

        void SeedFailures(ushort id, UdpRelayParticipant[] members)
        {
            Publish(id, members);
            for (int i = 0; i < members.Length; i++)
                for (int j = i + 1; j < members.Length; j++)
                    relay.AutoNativeWritten(id, members[i].Session, members[j].Session)!();
            relay.SetAutoRoster(id, []);
        }
    }

    static async Task ArenaAndAutoAsync(bool sameIp)
    {
        var clock = new TestClock();
        var local = IPAddress.Loopback; var remote = IPAddress.Parse("127.0.0.2");
        await using var relay = new PartyUdpRelay(local, local, new int[4], clock, auto: true);
        relay.Start();
        using var left = OpenClient(); using var right = OpenClient(remote);
        using var host = OpenClient(); using var guest = OpenClient(sameIp ? local : remote);
        UdpRelayParticipant Register(ushort actor, UdpClient client)
        {
            var participant = new UdpRelayParticipant(new object(), actor, 1, () => true, "mixed-" + actor);
            relay.Observe(participant.Session, ((IPEndPoint)client.Client.LocalEndPoint!).Address, ClientPort(client));
            return participant;
        }
        var a = Register(1, left); var b = Register(2, right);
        var c = Register(3, host); var d = Register(4, guest);
        PartyEndpointRow[] Rows(ushort x, ushort y) => [new(x, new(5, 1, 2, 31720, 512), 0), new(y, new(5, 1, 2, 31721, 512), 0)];
        ushort Auto(UdpRelayParticipant receiver, int opposite)
        {
            var rows = relay.RewriteAuto(1, 0, receiver.Session, [a.Identity, b.Identity], Rows(1, 2), out var written, out _)!;
            written!.Invoke(); return rows[opposite].Endpoint.Port;
        }
        relay.SetPartyRoster(1, [a, b]); Auto(a, 1); Auto(b, 0);
        relay.AutoNativeWritten(1, a.Session, b.Session, (a.Identity, 7, true))!();
        relay.SetPartyRoster(1, [a, b, c]);
        var scene = relay.AutoHint(1, a.Session);
        var active = relay.ReturnHint(a.Session, a.SelectionEpoch, 7, 1, a.Epoch);
        That(active is not null && scene is not null && relay.ReturnHint(a.Session, a.SelectionEpoch, 7, 2, a.Epoch) is null &&
            relay.ReturnHint(a.Session, a.SelectionEpoch, 7, 1, a.Epoch + 2) is null, "换队或同号重建不能承接旧提示");
        if (!sameIp)
        {
            scene!.Value.Written();
            That(!active!.Value.Current() && relay.ReturnHint(a.Session, a.SelectionEpoch, 7, 1, a.Epoch) is null,
                "新名册场景提示先写成，旧回营票据不能再消费");
        }
        relay.SetPartyRoster(1, []);
        var pending = relay.ReturnHint(a.Session, a.SelectionEpoch, 7, null, a.Epoch + 1);
        That(relay.ReturnHint(b.Session, b.SelectionEpoch, 7, null, b.Epoch + 1) is null &&
            relay.ReturnHint(a.Session, a.SelectionEpoch + 1, 7, null, a.Epoch + 1) is null &&
            relay.ReturnHint(a.Session, a.SelectionEpoch, 8, null, a.Epoch + 1) is null &&
            relay.ReturnHint(a.Session, a.SelectionEpoch, 7, null, a.Epoch + 3) is null,
            "临时队自动拆散，限原行程、原选角、原队长且没有二次入队");
        if (sameIp)
        {
            That(pending is { } live && live.Current(), "自动拆队后原队长提示仍可投递");
            pending!.Value.Written();
            That(!pending.Value.Current() && !active!.Value.Current(), "名册换版仍共用一次写成资格");
        }
        else That(pending is null, "拆队不能复活已写提示");
        relay.SetPartyRoster(1, [a, b]);
        ushort pa = Auto(b, 0), pb = Auto(a, 1);
        var room = UdpRelayGroup.Arena(Guid.NewGuid());
        async Task Arena(bool retired)
        {
            var match = Guid.NewGuid();
            relay.SetRoster(room, match, [c, d]);
            var rows = relay.Rewrite(room, Rows(3, 4), match);
            if (retired && sameIp)
            {
                That(rows.SequenceEqual(Rows(3, 4)), "同 IP 仅剩一个入口时整组回退，不接收旧 Auto 数据");
                Send(left, pb, 79); Send(right, pa, 80);
                await Task.WhenAll(ExpectNoPacketAsync(host), ExpectNoPacketAsync(guest));
                relay.SetRoster(room, match, []);
                return;
            }
            ushort pc = rows[0].Endpoint.Port, pd = rows[1].Endpoint.Port;
            That(pc != pd && relay.PortNumbers.Contains(pc) && relay.PortNumbers.Contains(pd) && pd != pb &&
                pc != (sameIp ? pb : pa), "Arena 按来源地址避开 Auto 在用或退休入口");
            await ExchangeAsync(host, guest, pc, pd, 32);
            if (!retired) await ExchangeAsync(left, right, pa, pb, 48);
            else { Send(left, pb, 79); Send(right, pa, 80); await Task.WhenAll(ExpectNoPacketAsync(host), ExpectNoPacketAsync(guest)); }
            relay.SetRoster(room, match, []);
            Send(host, pd, 81); Send(guest, pc, 82);
            await Task.WhenAll(ExpectNoPacketAsync(left), ExpectNoPacketAsync(right), ExpectNoPacketAsync(host), ExpectNoPacketAsync(guest));
        }
        await Arena(false);
        await ExchangeAsync(left, right, pa, pb, 64);
        relay.SetPartyRoster(1, []);
        clock.Advance(TimeSpan.FromSeconds(29)); relay.MaintainAutoRetired();
        await Arena(true);
        clock.Advance(TimeSpan.FromSeconds(30)); relay.MaintainAutoRetired();
        relay.SetPartyRoster(1, [a, b]);
        That(Auto(b, 0) == pa && Auto(a, 1) == pb, "两类退役入口到期可复用");
        await ExchangeAsync(left, right, pa, pb, 24);
    }

    static async Task RetiredLegacyIngressAsync(bool arena, bool learned)
    {
        await using var relay = new PartyUdpRelay(IPAddress.Loopback, IPAddress.Loopback, new int[4], new TestClock(), auto: true);
        relay.Start();
        var otherAddress = IPAddress.Parse("127.0.0.2");
        using var oldA = OpenClient();
        using var oldB = OpenClient(otherAddress);
        using var newA = OpenClient();
        using var newB = OpenClient(otherAddress);
        var oldFirst = new UdpRelayParticipant(new object(), 31, 1, () => true);
        var oldSecond = new UdpRelayParticipant(new object(), 32, 1, () => true);
        var first = new UdpRelayParticipant(new object(), 33, 1, () => true, "new-a");
        var second = new UdpRelayParticipant(new object(), 34, 1, () => true, "new-b");
        relay.Observe(first.Session, IPAddress.Loopback, ClientPort(newA));
        relay.Observe(second.Session, otherAddress, ClientPort(newB));
        PartyEndpointRow[] Rows(UdpRelayParticipant a, UdpRelayParticipant b) =>
            [new(a.Actor, new(5, 1, 2, 31720, 512), 0), new(b.Actor, new(5, 1, 2, 31720, 512), 0)];
        PartyEndpointRow[] Project(UdpRelayParticipant recipient)
        {
            var rows = relay.RewriteAuto(1, 0, recipient.Session, [first.Identity, second.Identity], Rows(first, second), out var written, out _)!;
            written?.Invoke();
            return rows;
        }
        relay.SetAutoRoster(1, [first, second]);
        Project(first); Project(second);
        relay.AutoNativeWritten(1, first.Session, second.Session)!();
        relay.SetAutoRoster(1, []);
        relay.Observe(oldFirst.Session, IPAddress.Loopback, ClientPort(oldA));
        relay.Observe(oldSecond.Session, otherAddress, ClientPort(oldB));
        var oldGroup = arena ? UdpRelayGroup.Arena(Guid.NewGuid()) : UdpRelayGroup.Party(2);
        var generation = Guid.NewGuid();
        relay.SetRoster(oldGroup, generation, [oldFirst, oldSecond]);
        That(!relay.NeedsAutoNativeSample(oldFirst.Session, oldSecond.Session), "旧 On/Arena 不进入 Auto 采样");
        var old = relay.Rewrite(oldGroup, Rows(oldFirst, oldSecond), generation);
        if (learned) await ExchangeAsync(oldA, oldB, old[0].Endpoint.Port, old[1].Endpoint.Port);
        relay.SetRoster(oldGroup, generation, []);
        relay.SetAutoRoster(1, [first, second]);
        ushort aPort = Project(second)[0].Endpoint.Port, bPort = Project(first)[1].Endpoint.Port;
        That(relay.PortNumbers.Contains(aPort) && relay.PortNumbers.Contains(bPort) && aPort != old[0].Endpoint.Port &&
            bPort != old[1].Endpoint.Port, learned ? "Auto 双向避开已学习的 legacy 退休入口" :
            "legacy 通告后零收包即解散，Auto 仍避开两个退休入口");
        Send(oldA, old[1].Endpoint.Port, 79);
        Send(oldB, old[0].Endpoint.Port, 80);
        await ExpectNoPacketAsync(newA);
        await ExpectNoPacketAsync(newB);
        await ExchangeAsync(newA, newB, aPort, bPort, 32);
    }

    static async Task LegacyRecipientMissingEndpointAsync()
    {
        var local = IPAddress.Loopback;
        var peerAddress = IPAddress.Parse("127.0.0.2");
        await using var relay = new PartyUdpRelay(local, local, new int[4], new TestClock(), auto: true);
        relay.Start();
        using var oldA = OpenClient();
        using var newA = OpenClient();
        using var newB = OpenClient(peerAddress);
        var a = new UdpRelayParticipant(new object(), 41, 1, () => true);
        var b = new UdpRelayParticipant(new object(), 42, 1, () => true);
        var c = new UdpRelayParticipant(new object(), 43, 1, () => true);
        var newFirst = new UdpRelayParticipant(new object(), 44, 1, () => true, "recipient-a");
        var newSecond = new UdpRelayParticipant(new object(), 45, 1, () => true, "recipient-b");
        PartyEndpointRow[] Rows(UdpRelayParticipant first, UdpRelayParticipant second) =>
            [new(first.Actor, new(5, 1, 2, 31720, 512), 0), new(second.Actor, new(5, 1, 2, 31720, 512), 0)];
        PartyEndpointRow[] Project(UdpRelayParticipant recipient)
        {
            var projected = relay.RewriteAuto(1, 0, recipient.Session, [newFirst.Identity, newSecond.Identity],
                Rows(newFirst, newSecond), out var written, out _)!;
            written?.Invoke();
            return projected;
        }
        relay.Observe(newFirst.Session, local, ClientPort(newA));
        relay.Observe(newSecond.Session, peerAddress, ClientPort(newB));
        relay.SetAutoRoster(1, [newFirst, newSecond]);
        Project(newFirst); Project(newSecond);
        relay.AutoNativeWritten(1, newFirst.Session, newSecond.Session)!();
        relay.SetAutoRoster(1, []);

        var oldGroup = UdpRelayGroup.Party(2);
        relay.Observe(b.Session, peerAddress, 31720);
        relay.Observe(c.Session, IPAddress.Parse("127.0.0.3"), 31720);
        relay.SetRoster(oldGroup, default, [a, b, c]);
        var targets = Rows(b, c);
        That(ReferenceEquals(relay.Rewrite(oldGroup, targets, recipient: a.Session), targets),
            "三人队中 A 未上报时，发给 A 的 B、C 两行保留原地址");

        relay.Observe(a.Session, local, ClientPort(oldA));
        relay.SetRoster(oldGroup, default, [a, b, c]);
        var published = relay.Rewrite(oldGroup, targets, recipient: a.Session);
        That(published.All(row => relay.PortNumbers.Contains(row.Endpoint.Port)),
            "A 已成为当前中继成员时，只有 B、C 行也能通告两条有向入口");
        relay.SetRoster(oldGroup, default, []);
        relay.SetAutoRoster(1, [newFirst, newSecond]);
        ushort newBPort = Project(newFirst)[1].Endpoint.Port, newAPort = Project(newSecond)[0].Endpoint.Port;
        That(relay.PortNumbers.Contains(newBPort) && published.All(row => row.Endpoint.Port != newBPort),
            "A 收到的两条入口零收包退休后均不能被 Auto 复用");
        foreach (var row in published) Send(oldA, row.Endpoint.Port, 79);
        await ExpectNoPacketAsync(newB);
        await ExchangeAsync(newA, newB, newAPort, newBPort, 32);
    }

    static async Task AutoSelectionEpochAsync()
    {
        await using var relay = new PartyUdpRelay(IPAddress.Loopback, IPAddress.Loopback, new int[4], new TestClock(), auto: true);
        relay.Start();
        var otherAddress = IPAddress.Parse("127.0.0.2");
        using var firstSocket = OpenClient();
        using var oldSocket = OpenClient(otherAddress);
        using var newSocket = OpenClient(otherAddress);
        var first = new UdpRelayParticipant(new object(), 51, 1, () => true, "epoch-a", SelectionEpoch: 1);
        var second = new UdpRelayParticipant(new object(), 52, 1, () => true, "epoch-b", SelectionEpoch: 1);
        relay.Observe(first.Session, IPAddress.Loopback, ClientPort(firstSocket));
        relay.Observe(second.Session, otherAddress, ClientPort(oldSocket));
        PartyEndpointRow[] Rows(UdpRelayParticipant peer) =>
            [new(first.Actor, new(5, 1, 2, 31720, 512), 0), new(peer.Actor, new(5, 1, 2, 31720, 512), 0)];
        ushort Project(UdpRelayParticipant recipient, long revision)
        {
            var rows = relay.RewriteAuto(1, revision, recipient.Session, [first.Identity, second.Identity], Rows(second), out var written, out _)!;
            written?.Invoke();
            return rows[ReferenceEquals(recipient.Session, first.Session) ? 1 : 0].Endpoint.Port;
        }
        relay.SetAutoRoster(1, [first, second], 1);
        Project(first, 1); Project(second, 1);
        relay.AutoNativeWritten(1, first.Session, second.Session)!();
        var previous = second;
        second = second with { Actor = 53, Epoch = 2, SelectionEpoch = 2 };
        relay.SetAutoRoster(1, [first, second], 2);
        That(relay.RewriteAuto(1, 1, first.Session, [first.Identity, second.Identity], Rows(previous), out _, out _) is null,
            "旧名册代次即使两会话相同也不能规划");
        That(relay.RewriteAuto(1, 2, first.Session, [first.Identity, previous.Identity], Rows(previous), out _, out _) is null,
            "同一连接换 Actor 后旧身份不能规划");
        That(relay.RewriteAuto(1, 2, first.Session, [first.Identity, second.Identity with { SelectionEpoch = 1 }], Rows(second), out _, out _) is null,
            "即使 Actor 编号相同也校验选角代次");
        ushort bPort = Project(first, 2), aPort = Project(second, 2);
        That(relay.PortNumbers.Contains(aPort) && relay.PortNumbers.Contains(bPort), "跳过迟到名册后新 Actor 仍按已知坏边走 L2");

        relay.SetAutoRoster(1, []);
        second = second with { Epoch = 3 };
        relay.SetAutoRoster(1, [first, second], 3);
        That(Project(first, 3) == bPort && Project(second, 3) == aPort, "同一选角内，成员换代后仍允许双方即时复用");
        await ExchangeAsync(firstSocket, oldSocket, aPort, bPort);
        relay.SetAutoRoster(1, []);
        second = second with { Epoch = 4, SelectionEpoch = 3 };
        relay.SetAutoRoster(1, [first, second], 4);
        ushort newBPort = Project(first, 4), newAPort = Project(second, 4);
        That(relay.PortNumbers.Contains(newAPort) && relay.PortNumbers.Contains(newBPort) && newAPort != aPort && newBPort != bPort,
            "同连接重选同一个 Actor 后，两个旧入口都不能复用");
        Send(firstSocket, bPort, 79);
        Send(oldSocket, aPort, 80);
        await ExpectNoPacketAsync(firstSocket);
        await ExpectNoPacketAsync(newSocket);
        using var freshFirst = OpenClient();
        await ExchangeAsync(freshFirst, newSocket, newAPort, newBPort, 32);
    }
}
