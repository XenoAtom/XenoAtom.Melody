// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Net;
using System.Text;
using XenoAtom.Melody.Builder.Qemu;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Devlink;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// What a machine tells everybody at its cable, so that its PC finds it (RFC 6762 and RFC 6763). The test reads and writes the packets itself.
/// </summary>
[TestClass]
public sealed class LocalNetworkTests : VmTest
{
    private const int MulticastDns = 5353, Port = 7700;
    private const string Type = "_melody._tcp.local";
    private static readonly IPAddress s_group6 = IPAddress.Parse("ff02::fb"), s_group4 = IPAddress.Parse("224.0.0.251");

    [TestMethod]
    public async Task The_machine_answers_by_its_name()
    {
        PairingFile pairing = VmTestFolder.Current.Pair();
        string key = pairing.GetMachineKeyHash(), name = $"{pairing.Name}.{Type}", host = $"melody-{key[..8]}.local";
        using var wire = new VmWire();
        var pc = new WirePc(wire);
        await using MelodyVm vm = await MelodyVm.StartAsync(new() { Network = VmNetwork.Wire, Wire = wire });

        // There is no router, so nobody gives the machine an address. It has the one that it chose itself. It asks first whether another machine has its names, and then tells them everybody.
        int probes = 0;
        WirePacket packet = await WaitForPacketAsync(vm, pc, "the machine to tell its name", null, packet =>
        {
            if (!packet.IsUdp(MulticastDns, MulticastDns)) return false;
            DnsText message = DnsText.Read(packet.Payload);
            if (message.Questions.Contains($"ANY {host}")) probes++;
            return message.Answers.Length > 0;
        });
        IPAddress address = packet.Source;
        Assert.IsTrue(address.IsIPv6LinkLocal, $"{address}");
        Assert.IsGreaterThanOrEqualTo(3, probes);
        AssertIsMulticast(packet, s_group6, [0x33, 0x33, 0, 0, 0, 0xFB]);
        AssertHasRecords(packet.Payload, address);

        // This PC asks for all machines of Melody. The question wants the answer only for itself, so it is none of the messages above.
        byte[] question = Ask(12, true, "_melody", "_tcp", "local");
        await AssertAnswersAsync();

        // Nobody has to be friendly in a network. None of these ends the service or its answers.
        byte[][] broken =
        [
            [], [0, 0, 0, 0, 0], question[..^3], [.. question[..5], 200, .. question[6..]], [0, 0, 0, 0, 255, 255, 255, 255, 255, 255, 255, 255],
            [0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0xC0, 12, 0, 12, 0, 1], [0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0xC0, 200, 0, 12, 0, 1], [0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 63, 1, 2, 3],
            [0, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 0, .. question[12..^4], 0, 33, 0x80, 1, 0, 0, 0, 120, 255, 255, 0, 0], [0, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 0, .. question[12..^4], 0, 16, 0x80, 1, 0, 0, 0, 120, 0, 2, 200, 1],
        ];
        var random = new Random(13);
        foreach (byte[] message in broken) await pc.SendToGroupAsync(s_group6, MulticastDns, message, TestContext.CancellationToken);
        for (int i = 0; i < 200; i++)
        {
            byte[] message = [0, 0, (byte)(random.Next(2) * 0x84), 0, 0, (byte)random.Next(4), 0, (byte)random.Next(4), 0, 0, 0, 0, .. new byte[random.Next(100)]];
            random.NextBytes(message.AsSpan(12));
            await pc.SendToGroupAsync(s_group6, MulticastDns, message, TestContext.CancellationToken);
        }
        await AssertAnswersAsync();

        // The server is at that address, also without a router.
        packet = await WaitForPacketAsync(vm, pc, "an answer of the server", () => pc.SendTcpAsync(packet.SourceCard, address, 50000, Port, isEnd: false, TestContext.CancellationToken), packet => packet is { Protocol: WirePacket.Tcp } && packet.Source.Equals(address));
        Assert.AreEqual(0x12, packet.Content[13], "It is not the beginning of a connection.");
        await pc.SendTcpAsync(packet.SourceCard, address, 50000, Port, isEnd: true, TestContext.CancellationToken);

        // Now the cable goes to a router. The machine has another address too, and answers to those that know only the old kind, for example "ping melody-1a2b3c4d.local".
        await vm.SetCableAsync(false);
        pc.IsRouter = true;
        await vm.SetCableAsync(true);
        packet = await WaitForPacketAsync(vm, pc, "the address of the router", () => pc.SendToGroupAsync(s_group4, MulticastDns, Ask(1, false, host.Split('.')), TestContext.CancellationToken),
            packet => packet.IsUdp(MulticastDns, MulticastDns) && packet.Destination.Equals(s_group4) && DnsText.Read(packet.Payload).Answers is [var answer] && answer.StartsWith("A ", StringComparison.Ordinal));
        AssertIsMulticast(packet, s_group4, [1, 0, 0x5E, 0, 0, 0xFB]);
        Assert.AreEqual(WirePc.MachineIPv4, packet.Source);
        Assert.AreEqual($"A {host} 120 only {WirePc.MachineIPv4}", DnsText.Read(packet.Payload).Answers.Single());
        Assert.Contains($"AAAA {host} 120 only {address}", DnsText.Read(packet.Payload).More);

        // The end of the machine is known at once. Nobody notices the button before melody.input runs.
        packet = await WaitForPacketAsync(vm, pc, "a goodbye", vm.PressPowerButtonAsync, packet => packet.IsUdp(MulticastDns, MulticastDns) && DnsText.Read(packet.Payload).Answers.Contains($"PTR {Type} 0 shared {name}"));
        TestContext.WriteLine(DnsText.Read(packet.Payload).ToString());
        await vm.WaitForPowerOffAsync(TimeSpan.FromSeconds(10));

        async Task AssertAnswersAsync()
        {
            WirePacket answer = await WaitForPacketAsync(vm, pc, "an answer", () => pc.SendToGroupAsync(s_group6, MulticastDns, question, TestContext.CancellationToken), packet => packet.IsUdp(MulticastDns, MulticastDns) && packet.Destination.Equals(WirePc.IPv6));
            Assert.AreEqual((address, 255, true), (answer.Source, answer.HopLimit, answer.HasRightChecksum));
            Assert.AreSequenceEqual([$"PTR {Type} 4500 shared {name}"], DnsText.Read(answer.Payload).Answers);
            AssertHasRecords(answer.Payload, address);
        }

        // An answer has no number, no questions, and the flags of an answer of the one who knows it.
        void AssertHasRecords(byte[] payload, IPAddress address)
        {
            DnsText message = DnsText.Read(payload);
            TestContext.WriteLine(message.ToString());
            Assert.AreSequenceEqual((byte[])[0, 0, 0x84, 0, 0, 0], payload[..6]);
            string[] records = [.. message.Answers, .. message.More];
            foreach (string record in (string[])[$"PTR {Type} 4500 shared {name}", $"SRV {name} 120 only 0 0 {Port} {host}", $"AAAA {host} 120 only {address}"]) Assert.ContainsSingle(records.Where(other => other == record), record);
            Assert.MatchesRegex($@"^TXT {name} 4500 only key={key} version=[0-9A-Za-z.-]+$", records.Single(static record => record.StartsWith("TXT ", StringComparison.Ordinal)));
        }

        static void AssertIsMulticast(WirePacket packet, IPAddress group, byte[] card)
        {
            Assert.AreEqual((group, 255, true), (packet.Destination, packet.HopLimit, packet.HasRightChecksum));
            Assert.AreSequenceEqual(card, packet.DestinationCard);
        }
    }

    /// <summary>A PC looks for the key of the machine, so it finds the machine under both names. It has the old one until the network knows the new one.</summary>
    [TestMethod]
    public async Task A_new_name_is_told_to_the_network()
    {
        PairingFile pairing = VmTestFolder.Current.Pair();
        string key = pairing.GetMachineKeyHash(), host = $"melody-{key[..8]}.local";
        using var wire = new VmWire();
        var pc = new WirePc(wire);
        using VmDisk disk = await VmDisk.CreatePreparedAsync();
        await using MelodyVm vm = await MelodyVm.StartAsync(new() { Disk = disk, Cards = ["virtio-net-pci", "virtio-net-pci"], Wire = wire });
        WirePacket first = await WaitForPacketAsync(vm, pc, "the first name", null, packet => packet.IsUdp(MulticastDns, MulticastDns) && DnsText.Read(packet.Payload).Answers.Contains($"PTR {Type} 4500 shared {pairing.Name}.{Type}"));
        AssertIdentity(DnsText.Read(first.Payload), pairing.Name);

        await ChangeSettingsAsync(vm, "melody.machine", new SettingEdit("name", SettingEditKind.Set, "\"lab-7\""));
        bool isNewKnown = false;
        await WaitForPacketAsync(vm, pc, "the end of the old name", null, packet =>
        {
            if (!packet.IsUdp(MulticastDns, MulticastDns)) return false;
            DnsText message = DnsText.Read(packet.Payload);
            TestContext.WriteLine(message.ToString());
            if (message.Answers.Contains($"PTR {Type} 4500 shared lab-7.{Type}"))
            {
                AssertIdentity(message, "lab-7");
                isNewKnown = true;
            }
            return message.Answers.Contains($"PTR {Type} 0 shared {pairing.Name}.{Type}");
        });
        Assert.IsTrue(isNewKnown, "For a moment, the machine had no name.");

        // The machine is still the same: its host and its key do not change.
        WirePacket answer = await WaitForPacketAsync(vm, pc, "an answer", () => pc.SendToGroupAsync(s_group6, MulticastDns, Ask(12, true, "_melody", "_tcp", "local"), TestContext.CancellationToken), static packet => packet.IsUdp(MulticastDns, MulticastDns) && packet.Destination.Equals(WirePc.IPv6));
        DnsText records = DnsText.Read(answer.Payload);
        TestContext.WriteLine(records.ToString());
        Assert.AreSequenceEqual([$"PTR {Type} 4500 shared lab-7.{Type}"], records.Answers);
        Assert.Contains($"SRV lab-7.{Type} 120 only 0 0 {Port} {host}", records.More);
        Assert.ContainsSingle(records.More.Where(record => record.StartsWith($"TXT lab-7.{Type} 4500 only key={key} ", StringComparison.Ordinal)));

        // A name alone would not let a paired PC find this machine during the handover.
        void AssertIdentity(DnsText message, string name)
        {
            string[] all = [.. message.Answers, .. message.More];
            Assert.Contains($"SRV {name}.{Type} 120 only 0 0 {Port} {host}", all);
            Assert.ContainsSingle(all.Where(record => record.StartsWith($"TXT {name}.{Type} 4500 only key={key} ", StringComparison.Ordinal)));
        }
    }

    /// <summary>Waits for a packet, and asks again when no answer comes, as every program does.</summary>
    private async Task<WirePacket> WaitForPacketAsync(MelodyVm vm, WirePc pc, string what, Func<Task>? ask, Func<WirePacket, bool> isRight)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60) * VmRun.Current.TimeoutFactor);
        while (true)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            if (ask is not null)
            {
                attempt.CancelAfter(TimeSpan.FromSeconds(2));
                await ask();
            }

            try
            {
                return await pc.ReceiveAsync(isRight, attempt.Token);
            }
            catch (OperationCanceledException) when (attempt.IsCancellationRequested && !TestContext.CancellationToken.IsCancellationRequested)
            {
                if (timeout.IsCancellationRequested) throw new AssertFailedException($"The test waited too long for {what}.{Environment.NewLine}{vm.Console.LastLines()}");
            }
        }
    }

    /// <summary>Writes a question.</summary>
    /// <param name="type">What to ask for.</param>
    /// <param name="onlyForThisPc">Whether the answer comes only to the one who asks.</param>
    /// <param name="name">The parts of the name.</param>
    private static byte[] Ask(byte type, bool onlyForThisPc, params string[] name) =>
        [0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, .. name.SelectMany(static part => (byte[])[(byte)part.Length, .. Encoding.ASCII.GetBytes(part)]), 0, 0, type, (byte)(onlyForThisPc ? 0x80 : 0), 1];

    /// <summary>A message in words. A record is its type, its name, for how many seconds it is right, whether only one machine can have it, and its content.</summary>
    private sealed record DnsText(string[] Questions, string[] Answers, string[] More)
    {
        public override string ToString() => $"Questions: {string.Join(", ", Questions)}{Environment.NewLine}Answers: {string.Join(", ", Answers)}{Environment.NewLine}More: {string.Join(", ", More)}";

        /// <summary>Reads a message of the machine, which has to be right to its last byte (RFC 1035, section 4.1).</summary>
        internal static DnsText Read(byte[] message)
        {
            int position = 12;
            string[] questions = ReadAll(4, ReadQuestion), answers = ReadAll(6, ReadRecord), others = ReadAll(8, ReadRecord), more = ReadAll(10, ReadRecord);
            Assert.AreEqual(message.Length, position, "There is something behind the last record.");
            return new DnsText(questions, answers, [.. others, .. more]);

            string[] ReadAll(int countOffset, Func<string> read)
            {
                var texts = new string[BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(countOffset))];
                for (int i = 0; i < texts.Length; i++) texts[i] = read();
                return texts;
            }

            string ReadQuestion()
            {
                string name = ReadName();
                int type = ReadNumber();
                ReadNumber();
                return $"{GetTypeName(type)} {name}";
            }

            string ReadRecord()
            {
                string name = ReadName();
                int type = ReadNumber(), @class = ReadNumber(), ttl = (ReadNumber() << 16) | ReadNumber(), end = ReadNumber() + position;
                Assert.AreEqual(1, @class & 0x7FFF);
                string content = type switch
                {
                    1 or 28 => new IPAddress(message[position..end]).ToString(),
                    12 => ReadName(),
                    33 => $"{ReadNumber()} {ReadNumber()} {ReadNumber()} {ReadName()}",
                    16 => ReadTexts(end),
                    _ => $"{end - position} bytes",
                };
                if (type is 1 or 28 or 47) position = end;
                Assert.AreEqual(end, position, "The length of the record is wrong.");
                return $"{GetTypeName(type)} {name} {ttl} {((@class & 0x8000) != 0 ? "only" : "shared")} {content}";
            }

            string ReadTexts(int end)
            {
                var texts = new List<string>();
                while (position < end)
                {
                    int length = message[position++];
                    texts.Add(Encoding.UTF8.GetString(message, position, length));
                    position += length;
                }
                return string.Join(' ', texts);
            }

            // The end of a name can be a place earlier in the message.
            string ReadName()
            {
                var parts = new List<string>();
                int? next = null;
                while (message[position] is not 0 and var length)
                {
                    if (length >= 0xC0)
                    {
                        int target = ((length & 63) << 8) | message[position + 1];
                        Assert.IsLessThan(position, target);
                        next ??= position + 2;
                        position = target;
                        continue;
                    }
                    parts.Add(Encoding.UTF8.GetString(message, position + 1, length));
                    position += 1 + length;
                }
                position = next ?? position + 1;
                return string.Join('.', parts);
            }

            int ReadNumber() => BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan((position += 2) - 2));
        }

        private static string GetTypeName(int type) => type switch { 1 => "A", 12 => "PTR", 16 => "TXT", 28 => "AAAA", 33 => "SRV", 47 => "NSEC", 255 => "ANY", _ => $"{type}" };
    }
}
