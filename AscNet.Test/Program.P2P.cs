using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using AscNet.Common.Database.Transfer;
using AscNet.Common.Database.Transfer.P2P;
using MongoDB.Driver;

namespace AscNet.Test
{
    internal partial class Program
    {
        private static void ValidateP2P()
        {
            ValidateP2PPairingCode();
            ValidateP2PAsync().GetAwaiter().GetResult();
            Console.WriteLine("P2P checks passed.");
        }

        private static PairingOffer P2POffer(int port, TimeSpan? lifetime = null) =>
            PairingOffer.Create("Test PC", "windows", new[] { IPAddress.Loopback, IPAddress.Parse("192.168.1.20"), IPAddress.IPv6Loopback }, port, lifetime);

        private static void ValidateP2PPairingCode()
        {
            using PairingOffer offer = P2POffer(51234);
            string text = offer.Code.Encode();
            AssertEqual(true, text.StartsWith(PairingCode.Prefix, StringComparison.Ordinal), "P2P code prefix");
            AssertEqual(true, text.Length < 300, "P2P code fits a small QR");
            PairingCode parsed = PairingCode.Parse(text);
            AssertEqual("Test PC", parsed.DeviceName, "P2P code device name");
            AssertEqual("windows", parsed.Platform, "P2P code platform");
            AssertEqual(51234, parsed.Port, "P2P code port");
            AssertEqual(3, parsed.Addresses.Count, "P2P code address count");
            AssertEqual(IPAddress.IPv6Loopback, parsed.Addresses[2], "P2P code IPv6 address");
            AssertEqual(true, parsed.Secret.Span.SequenceEqual(offer.Code.Secret.Span), "P2P code secret");
            AssertEqual(true, parsed.KeyFingerprint.Span.SequenceEqual(offer.Code.KeyFingerprint.Span), "P2P code fingerprint");
            AssertEqual(offer.Code.ExpiresUtc, parsed.ExpiresUtc, "P2P code expiry");

            using PairingOffer named = PairingOffer.Create("アリスの Pixel", "android", new[] { IPAddress.Parse("10.0.0.5") }, 40000);
            AssertEqual("アリスの Pixel", PairingCode.Parse(named.Code.Encode()).DeviceName, "P2P code UTF-8 name");

            void Refused(string? code, string name, DateTimeOffset? now = null)
            {
                try
                {
                    PairingCode.Parse(code!, now ?? DateTimeOffset.UtcNow);
                }
                catch (P2PException)
                {
                    return;
                }
                throw new InvalidDataException($"{name}: code was accepted.");
            }

            string body = text[PairingCode.Prefix.Length..];
            Refused(text, "P2P expired code", DateTimeOffset.UtcNow.AddMinutes(6));
            Refused(text, "P2P code from far past (clock skew)", DateTimeOffset.UtcNow.AddMinutes(-20));
            Refused(null, "P2P null code");
            Refused("", "P2P empty code");
            Refused("cradle-pair:v2:" + body, "P2P wrong prefix");
            Refused("https://example.com/" + body, "P2P URL instead of code");
            Refused(PairingCode.Prefix + body[..^6], "P2P truncated code");
            Refused(PairingCode.Prefix + body + "AAAA", "P2P extra bytes");
            Refused(PairingCode.Prefix + body[..^1] + "!", "P2P invalid characters");
            Refused(PairingCode.Prefix + body + "=", "P2P padded code");
            // Character 3 carries the expiry's high bits: a garbled one gives an absurd expiry, which is refused.
            Refused(PairingCode.Prefix + body[..3] + (body[3] == 'z' ? 'y' : 'z') + body[4..], "P2P garbled expiry");
            byte[] raw = Convert.FromBase64String(PadBase64(body));
            raw[0] = 2;
            Refused(PairingCode.Prefix + Convert.ToBase64String(raw).TrimEnd('=').Replace('+', '-').Replace('/', '_'), "P2P version 2 code");
            byte[] badCount = Convert.FromBase64String(PadBase64(body));
            badCount[11] = 0;
            Refused(PairingCode.Prefix + Convert.ToBase64String(badCount).TrimEnd('=').Replace('+', '-').Replace('/', '_'), "P2P zero addresses");

            bool threw = false;
            try { P2POffer(51234, TimeSpan.FromHours(1)).Dispose(); } catch (ArgumentOutOfRangeException) { threw = true; }
            AssertEqual(true, threw, "P2P offer refuses a long lifetime");

            // A code names only addresses on the local network: scanning one never sends the save across the internet.
            foreach (string outside in new[] { "8.8.8.8", "100.64.0.1", "2001:4860:4860::8888", "::ffff:8.8.4.4" })
            {
                bool refused = false;
                try { PairingOffer.Create("PC", "windows", new[] { IPAddress.Parse(outside) }, 40000).Dispose(); } catch (P2PException) { refused = true; }
                AssertEqual(true, refused, "P2P code refuses the public address " + outside);
            }
            foreach (string inside in new[] { "10.1.2.3", "172.16.0.9", "172.31.255.1", "192.168.0.2", "169.254.1.1", "fe80::1", "fd12::5", "::ffff:192.168.1.4" })
                PairingOffer.Create("PC", "windows", new[] { IPAddress.Parse(inside) }, 40000).Dispose();
            byte[] publicCode = Convert.FromBase64String(PadBase64(body));
            // version (1) + expiry (8) + port (2) + address count (1) + length (1): the first address starts at byte 13.
            AssertEqual((byte)4, publicCode[12], "P2P first address is IPv4");
            publicCode[13] = 8; publicCode[14] = 8; publicCode[15] = 8; publicCode[16] = 8;
            Refused(PairingCode.Prefix + Convert.ToBase64String(publicCode).TrimEnd('=').Replace('+', '-').Replace('/', '_'), "P2P code naming a public address");

            // Names the screen shows cannot hide what they are.
            foreach (string name in new[] { "evil\u202Eexe.cod", "a\u200Bb", "line\nbreak", "   ", "\uE000" })
            {
                bool refused = false;
                try { PairingOffer.Create(name, "windows", new[] { IPAddress.Loopback }, 40000).Dispose(); } catch (P2PException) { refused = true; }
                AssertEqual(true, refused, "P2P device name with hidden or control characters is refused");
            }
        }

        private static string PadBase64(string url)
        {
            string s = url.Replace('-', '+').Replace('_', '/');
            return s + new string('=', (4 - s.Length % 4) % 4);
        }

        private enum P2PTamper { None, FlipBit, Replay, Swap, Drop }

        /// <summary>Wraps the scanner's socket stream. Write 1 is the hello, write 2 the confirmation, records start at 3.</summary>
        private sealed class P2PTamperStream : Stream
        {
            private readonly Stream inner;
            private readonly P2PTamper mode;
            private readonly int target;
            private int writes;
            private byte[]? previous;
            private byte[]? held;

            public P2PTamperStream(Stream inner, P2PTamper mode, int target)
            {
                this.inner = inner;
                this.mode = mode;
                this.target = target;
            }

            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
            {
                int index = ++writes;
                byte[] data = buffer.ToArray();
                if (index == target)
                {
                    switch (mode)
                    {
                        case P2PTamper.FlipBit:
                            data[data.Length / 2] ^= 0x40;
                            break;
                        case P2PTamper.Replay:
                            await inner.WriteAsync(previous!, ct);
                            return;
                        case P2PTamper.Swap:
                            held = data;
                            return;
                        case P2PTamper.Drop:
                            return;
                    }
                }
                await inner.WriteAsync(data, ct);
                if (held is not null && index == target + 1)
                {
                    await inner.WriteAsync(held, ct);
                    held = null;
                }
                previous = data;
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
                WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => inner.ReadAsync(buffer, ct);
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => inner.ReadAsync(buffer, offset, count, ct);
            public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
            public override void Flush() => inner.Flush();
            public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
            public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    inner.Dispose();
                base.Dispose(disposing);
            }
        }

        /// <summary>Runs both ends over a real loopback TCP connection. Returns each side's outcome (null = no error).</summary>
        private static async Task<(Exception? Initiator, Exception? Responder)> P2PRun(
            Func<PairingCode, PairingCode>? alterCode,
            Func<SecureChannel, Task> initiatorWork,
            Func<SecureChannel, Task> responderWork,
            P2PTamper tamper = P2PTamper.None, int tamperTarget = 0)
        {
            TcpListener listener = new(IPAddress.Loopback, 0);
            listener.Start(1);
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using PairingOffer offer = P2POffer(port);
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));
            try
            {
                PairingCode scanned = PairingCode.Parse(offer.Code.Encode());
                if (alterCode is not null)
                    scanned = alterCode(scanned);

                Task<Exception?> responder = Task.Run(async () =>
                {
                    try
                    {
                        using TcpClient accepted = await listener.AcceptTcpClientAsync(cts.Token);
                        listener.Stop(); // single connection: stop listening as soon as one arrives
                        accepted.NoDelay = true;
                        await using SecureChannel channel = await SecureChannel.AcceptAsync(accepted.GetStream(), offer, cts.Token);
                        await responderWork(channel);
                        return null;
                    }
                    catch (Exception e) { return e; }
                });
                Task<Exception?> initiator = Task.Run(async () =>
                {
                    try
                    {
                        using TcpClient client = new();
                        client.NoDelay = true;
                        await client.ConnectAsync(IPAddress.Loopback, port, cts.Token);
                        Stream stream = new P2PTamperStream(client.GetStream(), tamper, tamperTarget);
                        await using SecureChannel channel = await SecureChannel.ConnectAsync(stream, scanned, cts.Token);
                        await initiatorWork(channel);
                        return null;
                    }
                    catch (Exception e) { return e; }
                });
                return (await initiator, await responder);
            }
            finally
            {
                listener.Stop();
            }
        }

        private static void AssertP2PFailure(Exception? e, string name)
        {
            if (e is null)
                throw new InvalidDataException($"{name}: expected a failure, got success.");
            if (e is not P2PException)
                throw new InvalidDataException($"{name}: expected a P2P failure, got {e.GetType().Name}: {e.Message}");
        }

        private static void AssertP2PSuccess(Exception? e, string name)
        {
            if (e is not null)
                throw new InvalidDataException($"{name}: {e.GetType().Name}: {e.Message}");
        }

        private static async Task ValidateP2PAsync()
        {
            byte[] message = RandomNumberGenerator.GetBytes(SecureChannel.MaxPlaintext - 1);

            // Round trip both ways, including a full-size record and an empty one.
            var ok = await P2PRun(null,
                async ch =>
                {
                    await ch.SendAsync(RecordType.Chunk, message);
                    await ch.SendAsync(RecordType.Chunk, ReadOnlyMemory<byte>.Empty);
                    Record reply = await ch.ReceiveAsync();
                    AssertEqual(RecordType.Ack, reply.Type, "P2P reply type");
                    AssertEqual("pong", System.Text.Encoding.UTF8.GetString(reply.Payload), "P2P reply payload");
                },
                async ch =>
                {
                    Record first = await ch.ReceiveAsync();
                    AssertEqual(true, first.Payload.AsSpan().SequenceEqual(message), "P2P full-size record intact");
                    Record second = await ch.ReceiveAsync();
                    AssertEqual(0, second.Payload.Length, "P2P empty record");
                    await ch.SendAsync(RecordType.Ack, "pong"u8.ToArray());
                    Record close = await ch.ReceiveAsync();
                    AssertEqual(RecordType.Close, close.Type, "P2P close record");
                });
            AssertP2PSuccess(ok.Initiator, "P2P round trip (scanner)");
            AssertP2PSuccess(ok.Responder, "P2P round trip (receiver)");

            static async Task Receive(SecureChannel ch) { await ch.ReceiveAsync(); await ch.ReceiveAsync(); }
            static async Task SendTwo(SecureChannel ch)
            {
                await ch.SendAsync(RecordType.Chunk, "one"u8.ToArray());
                await ch.SendAsync(RecordType.Chunk, "two"u8.ToArray());
                await ch.ReceiveAsync(); // wait for the receiver to finish or hang up
            }

            // Wrong secret: neither side gets a channel.
            var wrongSecret = await P2PRun(c => new PairingCode(c.DeviceName, c.Platform, c.Addresses, c.Port, c.ExpiresUtc,
                RandomNumberGenerator.GetBytes(32), c.KeyFingerprint), SendTwo, Receive);
            AssertP2PFailure(wrongSecret.Initiator, "P2P wrong secret (scanner)");
            AssertP2PFailure(wrongSecret.Responder, "P2P wrong secret (receiver)");
            AssertEqual(true, wrongSecret.Initiator!.Message.Contains("does not match"), "P2P wrong secret is detected at key confirmation");

            // A different device answering (fingerprint mismatch) is refused by the scanner before it sends anything else.
            var wrongDevice = await P2PRun(c => new PairingCode(c.DeviceName, c.Platform, c.Addresses, c.Port, c.ExpiresUtc,
                c.Secret, SHA256.HashData("someone else"u8)), SendTwo, Receive);
            AssertP2PFailure(wrongDevice.Initiator, "P2P wrong device (scanner)");
            AssertEqual(true, wrongDevice.Initiator!.Message.Contains("not the one"), "P2P wrong device message");
            AssertP2PFailure(wrongDevice.Responder, "P2P wrong device (receiver)");

            // Altered hello / confirmation bytes break pairing on the receiver.
            var badConfirm = await P2PRun(null, SendTwo, Receive, P2PTamper.FlipBit, 2);
            AssertP2PFailure(badConfirm.Responder, "P2P altered confirmation (receiver)");
            var badHello = await P2PRun(null, SendTwo, Receive, P2PTamper.FlipBit, 1);
            AssertP2PFailure(badHello.Initiator, "P2P altered hello (scanner)");
            AssertP2PFailure(badHello.Responder, "P2P altered hello (receiver)");

            // Records: altered, replayed, reordered and dropped records are all rejected by the receiver.
            foreach ((P2PTamper mode, int target, string label) in new[]
            {
                (P2PTamper.FlipBit, 3, "altered record"),
                (P2PTamper.Replay, 4, "replayed record"),
                (P2PTamper.Swap, 3, "reordered records"),
                (P2PTamper.Drop, 3, "dropped record"),
            })
            {
                Exception? received = null;
                var result = await P2PRun(null,
                    async ch =>
                    {
                        await ch.SendAsync(RecordType.Chunk, "one"u8.ToArray());
                        await ch.SendAsync(RecordType.Chunk, "two"u8.ToArray());
                        await ch.SendAsync(RecordType.Chunk, "three"u8.ToArray());
                        try { await ch.ReceiveAsync(); } catch (P2PException) { }
                    },
                    async ch =>
                    {
                        try
                        {
                            Record a = await ch.ReceiveAsync();
                            AssertEqual("one", System.Text.Encoding.UTF8.GetString(a.Payload), $"P2P {label}: first record");
                            Record b = await ch.ReceiveAsync();
                            AssertEqual("two", System.Text.Encoding.UTF8.GetString(b.Payload), $"P2P {label}: second record");
                            await ch.ReceiveAsync();
                        }
                        catch (Exception e) { received = e; throw; }
                    }, mode, target);
                AssertP2PFailure(result.Responder, $"P2P {label}");
                AssertEqual(true, received is P2PException, $"P2P {label} raises a P2P error");
            }

            // A QR can be used for one connection only.
            using (PairingOffer once = P2POffer(1))
            {
                AssertEqual(true, InvokeTryUse(once), "P2P offer first use");
                AssertEqual(false, InvokeTryUse(once), "P2P offer second use refused");
            }

            await ValidateP2POfferSurvivesStrangers();
            await ValidateP2PCancelBreaksChannel();

            // An expired code is refused before connecting.
            using (PairingOffer brief = PairingOffer.Create("Old", "windows", new[] { IPAddress.Loopback }, 1, TimeSpan.FromMinutes(1),
                       DateTimeOffset.UtcNow.AddMinutes(-2)))
            {
                bool refused = false;
                try { await SecureChannel.ConnectAsync(Stream.Null, brief.Code); } catch (P2PException) { refused = true; }
                AssertEqual(true, refused, "P2P expired code refused at connect");
                refused = false;
                try { await SecureChannel.AcceptAsync(Stream.Null, brief); } catch (P2PException) { refused = true; }
                AssertEqual(true, refused, "P2P expired offer refused at accept");
            }

            await ValidateP2PArchiveTransfer();
        }

        /// <summary>A device that connects first without the code (a port scan) does not use up the QR.</summary>
        private static async Task ValidateP2POfferSurvivesStrangers()
        {
            TcpListener listener = new(IPAddress.Loopback, 0);
            listener.Start(2);
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using PairingOffer offer = P2POffer(port);
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));
            try
            {
                PairingCode real = PairingCode.Parse(offer.Code.Encode());
                PairingCode stranger = new(real.DeviceName, real.Platform, real.Addresses, real.Port, real.ExpiresUtc, RandomNumberGenerator.GetBytes(32), real.KeyFingerprint);
                async Task<(Exception? Scanner, Exception? Receiver)> Attempt(PairingCode code)
                {
                    Task<Exception?> receiver = Task.Run(async () =>
                    {
                        try
                        {
                            using TcpClient accepted = await listener.AcceptTcpClientAsync(cts.Token);
                            await using SecureChannel channel = await SecureChannel.AcceptAsync(accepted.GetStream(), offer, cts.Token);
                            return null;
                        }
                        catch (Exception e) { return e; }
                    });
                    Task<Exception?> scanner = Task.Run(async () =>
                    {
                        try
                        {
                            using TcpClient client = new();
                            await client.ConnectAsync(IPAddress.Loopback, port, cts.Token);
                            await using SecureChannel channel = await SecureChannel.ConnectAsync(client.GetStream(), code, cts.Token);
                            return null;
                        }
                        catch (Exception e) { return e; }
                    });
                    return (await scanner, await receiver);
                }
                var strangerRun = await Attempt(stranger);
                AssertP2PFailure(strangerRun.Receiver, "P2P stranger without the code is refused");
                AssertEqual(false, offer.IsUsed, "P2P a stranger does not use up the code");
                var realRun = await Attempt(real);
                AssertP2PSuccess(realRun.Scanner, "P2P the real device still pairs (scanner)");
                AssertP2PSuccess(realRun.Receiver, "P2P the real device still pairs (receiver)");
                AssertEqual(true, offer.IsUsed, "P2P the code is used by the paired device");
                var again = await Attempt(real);
                AssertP2PFailure(again.Receiver, "P2P the code admits one paired device only");
            }
            finally
            {
                listener.Stop();
            }
        }

        /// <summary>A cancelled read may stop mid-record; the channel refuses further use instead of reading out of step.</summary>
        private static async Task ValidateP2PCancelBreaksChannel()
        {
            Exception? afterCancel = null;
            bool cancelled = false;
            var run = await P2PRun(null,
                async ch =>
                {
                    await Task.Delay(800);
                    try { await ch.SendAsync(RecordType.Chunk, "late"u8.ToArray()); } catch (P2PException) { }
                },
                async ch =>
                {
                    using CancellationTokenSource quick = new(TimeSpan.FromMilliseconds(150));
                    try { await ch.ReceiveAsync(quick.Token); } catch (OperationCanceledException) { cancelled = true; }
                    try { await ch.ReceiveAsync(); } catch (Exception e) { afterCancel = e; }
                });
            AssertP2PSuccess(run.Responder, "P2P cancel run (receiver)");
            AssertEqual(true, cancelled, "P2P the read was cancelled");
            AssertEqual(true, afterCancel is P2PException, "P2P a cancelled channel is not used again");
        }

        private static bool InvokeTryUse(PairingOffer offer) =>
            (bool)typeof(PairingOffer).GetMethod("TryUse", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .Invoke(offer, null)!;

        private static async Task ValidateP2PArchiveTransfer()
        {
            string scratch = Path.Combine(Path.GetTempPath(), "ascnet-p2p-" + Guid.NewGuid().ToString("N"));
            IMongoDatabase db = AscNet.Common.Common.db.Client.GetDatabase(AscNet.Common.Common.db.DatabaseNamespace.DatabaseName + "_p2p");
            try
            {
                Directory.CreateDirectory(scratch);
                db.Client.DropDatabase(db.DatabaseNamespace.DatabaseName);
                SeedDbToolSample(db, "p2p");
                // Incompressible data so the archive spans many records.
                db.GetCollection<MongoDB.Bson.BsonDocument>("p2p_blob").InsertMany(Enumerable.Range(0, 6).Select(i =>
                    new MongoDB.Bson.BsonDocument { { "_id", i }, { "data", new MongoDB.Bson.BsonBinaryData(RandomNumberGenerator.GetBytes(100_000)) } }));
                string source = Path.Combine(scratch, "source" + DatabaseArchive.Extension);
                ArchiveManifest exported = await DatabaseArchive.ExportToFileAsync(db, source, "p2p-test");
                AssertEqual(true, new FileInfo(source).Length > 8L * ArchiveTransfer.ChunkBytes, "P2P archive spans several records");

                string inbox = Path.Combine(scratch, "inbox");
                ReceivedArchive? received = null;
                TransferHeader? shown = null;
                var transfer = await P2PRun(null,
                    ch => ArchiveTransfer.SendAsync(ch, source, "Test PC"),
                    async ch => received = await ArchiveTransfer.ReceiveAsync(ch, inbox, 64L * 1024 * 1024, h => { shown = h; return true; }));
                AssertP2PSuccess(transfer.Initiator, "P2P archive send");
                AssertP2PSuccess(transfer.Responder, "P2P archive receive");
                AssertEqual(true, File.ReadAllBytes(source).AsSpan().SequenceEqual(File.ReadAllBytes(received!.Path)), "P2P archive arrives identical");
                AssertEqual(exported.DocumentCount, received.Verified.DocumentCount, "P2P received archive verifies");
                AssertEqual(exported.DocumentCount, shown!.Manifest.DocumentCount, "P2P header shows document counts before accepting");
                AssertEqual(1, Directory.GetFiles(inbox).Length, "P2P inbox holds only the verified file");

                // Over the receiver's size limit: refused, nothing left behind.
                string small = Path.Combine(scratch, "small-inbox");
                var oversize = await P2PRun(null,
                    ch => ArchiveTransfer.SendAsync(ch, source, "Test PC"),
                    ch => ArchiveTransfer.ReceiveAsync(ch, small, 1024));
                AssertP2PFailure(oversize.Responder, "P2P oversize archive refused (receiver)");
                AssertP2PFailure(oversize.Initiator, "P2P oversize archive refused (sender)");
                AssertEqual(0, Directory.Exists(small) ? Directory.GetFiles(small).Length : 0, "P2P oversize leaves no file");

                // User declines on the receiving screen.
                string declined = Path.Combine(scratch, "declined-inbox");
                var no = await P2PRun(null,
                    ch => ArchiveTransfer.SendAsync(ch, source, "Test PC"),
                    ch => ArchiveTransfer.ReceiveAsync(ch, declined, 64L * 1024 * 1024, _ => false));
                AssertP2PFailure(no.Responder, "P2P declined archive (receiver)");
                AssertP2PFailure(no.Initiator, "P2P declined archive (sender)");
                AssertEqual(0, Directory.Exists(declined) ? Directory.GetFiles(declined).Length : 0, "P2P declined leaves no file");
                AssertEqual(true, no.Initiator!.Message.Contains("did not accept"), "P2P the sender stops at the receiver's no, before sending data");
                AssertEqual("Test PC", shown.Sender, "P2P the receiver is told who sends");

                // A description that does not match what arrives, an empty record, or a malformed description is refused.
                ArchiveManifest real = DatabaseArchive.ReadManifest(source);
                string sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source))).ToLowerInvariant();
                async Task<Exception?> Manual(string label, Func<TransferHeader, TransferHeader> header, bool emptyChunk = false)
                {
                    string box = Path.Combine(scratch, "manual-" + label);
                    var result = await P2PRun(null,
                        async ch =>
                        {
                            TransferHeader h = header(new TransferHeader { Bytes = new FileInfo(source).Length, Sha256 = sha, Manifest = DatabaseArchive.ReadManifest(source), Sender = "Test PC" });
                            await ch.SendAsync(RecordType.Header, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(h,
                                new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase }));
                            Record go = await ch.ReceiveAsync();
                            if (!System.Text.Encoding.UTF8.GetString(go.Payload).Contains("\"ok\":true"))
                                return;
                            if (emptyChunk)
                                await ch.SendAsync(RecordType.Chunk, ReadOnlyMemory<byte>.Empty);
                            byte[] all = File.ReadAllBytes(source);
                            for (int at = 0; at < all.Length; at += ArchiveTransfer.ChunkBytes)
                                await ch.SendAsync(RecordType.Chunk, all.AsMemory(at, Math.Min(ArchiveTransfer.ChunkBytes, all.Length - at)));
                            await ch.SendAsync(RecordType.End, ReadOnlyMemory<byte>.Empty);
                            try { await ch.ReceiveAsync(); } catch (P2PException) { }
                        },
                        ch => ArchiveTransfer.ReceiveAsync(ch, box, 64L * 1024 * 1024));
                    AssertEqual(result.Responder is null ? 1 : 0, Directory.Exists(box) ? Directory.GetFiles(box).Length : 0, $"P2P {label}: only an accepted transfer keeps a file");
                    return result.Responder;
                }
                AssertP2PFailure(await Manual("platform", h => { h.Manifest.Platform = "android-other"; return h; }), "P2P a description from another device is refused");
                AssertP2PFailure(await Manual("created", h => { h.Manifest.CreatedUtc = h.Manifest.CreatedUtc.AddDays(-1); return h; }), "P2P a description with another date is refused");
                AssertP2PFailure(await Manual("empty", h => h, emptyChunk: true), "P2P an empty record is refused");
                AssertP2PFailure(await Manual("nullsha", h => { h.Sha256 = null!; return h; }), "P2P a description without a checksum is refused");
                AssertP2PFailure(await Manual("nomanifest", h => { h.Manifest = null!; return h; }), "P2P a description without contents is refused");
                AssertP2PFailure(await Manual("bidi", h => { h.Sender = "evil\u202Ecod"; return h; }), "P2P a sender name with hidden characters is refused");
                AssertP2PSuccess(await Manual("good", h => h), "P2P a hand-made but correct transfer is accepted");
            }
            finally
            {
                db.Client.DropDatabase(db.DatabaseNamespace.DatabaseName);
                try { Directory.Delete(scratch, recursive: true); } catch (IOException) { }
            }
        }
    }
}
