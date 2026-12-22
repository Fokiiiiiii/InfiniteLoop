# Sharing a save between devices (P2P, QR pairing)

This page describes how Cradle moves a save between a PC and an Android device on the same local network, paired by
scanning a QR code. It builds on the portable database archive (`.ildb`) described in [dbtool.md](dbtool.md).

## Status

| Part | State |
| --- | --- |
| Pairing code format (`cradle-pair:v1`) | **Implemented** — `AscNet.Common/Database/Transfer/P2P/PairingCode.cs` |
| Encrypted channel (handshake, records) | **Implemented** — `SecureChannel.cs` |
| Archive transfer over the channel | **Implemented** — `ArchiveTransfer.cs` |
| Tests (`AscNet.Test --p2p-only`, in CI) | **Implemented** — loopback TCP, tampering, wrong code, expiry, real archive |
| Listener / connect wiring in the server or the dbtool page | Planned |
| QR display (PC dbtool page, Android launcher) | Planned |
| Camera scan in the Android launcher | Planned |
| Confirmation screen and import after receiving | Planned (import itself exists: `DatabaseArchive.ImportAsync`) |
| Per-account copy and merge | Planned, after v1 |

Nothing in this change opens a port. The library code only runs when a caller hands it a connected stream.

## The flow (v1)

1. **The receiving device shows a QR code.** It is the device whose save will be replaced. It picks a free TCP port,
   makes a fresh key pair and a 32-byte random secret, and shows the code. It listens only while the code is on screen.
2. **The sending device scans it** (camera on Android; on PC, paste the text under the QR or use a webcam later) and
   connects over the local network to one of the addresses in the code.
3. **Pairing.** Both sides run the handshake below. If the scanner did not really read this screen's code, or another
   device answers, pairing fails and nothing else is sent.
4. **Transfer.** The sender exports a fresh `.ildb` archive (existing exporter) and streams it in encrypted records.
5. **Check and confirm.** The receiver checks size, SHA-256 and the archive's own per-collection hashes, then shows:
   source device name and platform, archive date, number of collections and documents. The user presses *Replace my
   save* or *Cancel*.
6. **Import.** On confirm, `DatabaseArchive.ImportAsync` runs, which **always takes a backup first**, so the change can
   be undone from the dbtool page's backup list.
7. **Close.** The connection and listener close after the transfer, on cancel, on any error, and when the code expires
   (5 minutes). A code admits one connection; showing the screen again makes a new code, key and secret.

Both directions work the same way (PC → Android and Android → PC); only "who shows the QR" changes.

## Pairing code

Text form: `cradle-pair:v1:` + base64url (no padding) of this record, all integers big-endian:

| Field | Size | Notes |
| --- | --- | --- |
| version | 1 | `1` |
| expires | 8 | Unix seconds; default now + 5 min, at most 10 min ahead |
| port | 2 | non-zero |
| address count | 1 | 1–8 |
| addresses | 1 + 4/16 each | length byte (4 or 16) + IPv4/IPv6 bytes; local network only (see below) |
| secret | 32 | random, single use |
| key fingerprint | 32 | SHA-256 of the receiver's uncompressed P-256 public key (65 bytes) |
| platform | 1 + ≤16 | UTF-8, e.g. `windows`, `android` |
| device name | 1 + ≤64 | UTF-8, no control, format (e.g. U+202E), separator or private-use characters |

A typical code is about 130–200 characters (one to three addresses), which fits a QR code that phones read easily. Parsing is strict: wrong prefix,
bad or non-canonical base64url, wrong lengths, extra bytes, unknown version, zero addresses, an expired code, or a code
that claims to be valid for more than 10 minutes (clock skew or forgery) are refused with a plain message.

Addresses must be private, link-local or loopback (10/8, 172.16/12, 192.168/16, 169.254/16, 127/8, fc00::/7,
fe80::/10, ::1; IPv4-mapped forms count as IPv4). A code naming any other address is refused, so scanning a crafted
QR can never send the save to a host on the internet.

The code is a secret while it is valid. Anyone who photographs the screen within those 5 minutes and reaches the
network could pair instead of the intended phone; the receiving screen shows the connecting device's name and asks for
confirmation before importing, and the code works only once. It is used up only by a connection that completed the
handshake (proved it has the secret); a device that merely connects first, such as a port scan, fails the handshake
and the real device can still pair.

## Handshake

The scanner is the *initiator*, the device showing the code is the *responder*. All primitives are .NET 8 built-ins
(`ECDiffieHellman` P-256, `HKDF`, `HMACSHA256`, `AesGcm`, `CryptographicOperations.FixedTimeEquals`). No extra
packages.

```
I → R  ClientHello = "CRDL" | 0x01 | I_pub (65) | nonce_i (32)
R → I  ServerHello = R_pub (65) | nonce_r (32) | confirm_r (32)
I → R  confirm_i (32)

I checks SHA-256(R_pub) == fingerprint from the QR (constant-time)
z     = ECDH(own private key, peer public key)               (fresh keys on both sides)
th    = SHA-256(ClientHello | R_pub | nonce_r)
prk   = HKDF-Extract(SHA-256, salt = th, ikm = z | secret)
k_i2r = HKDF-Expand(prk, "cradle-p2p v1 i2r key", 32)
k_r2i = HKDF-Expand(prk, "cradle-p2p v1 r2i key", 32)
c_i   = HKDF-Expand(prk, "cradle-p2p v1 i confirm", 32)
c_r   = HKDF-Expand(prk, "cradle-p2p v1 r confirm", 32)
confirm_r = HMAC-SHA256(c_r, th | "responder")
confirm_i = HMAC-SHA256(c_i, th | "initiator")
```

- The **fingerprint** binds the connection to the screen that was scanned: a different device on the network cannot
  answer in its place.
- The **secret** is mixed into the key schedule, so a device that did not scan the code cannot complete the handshake
  even if it connects first.
- **Key confirmation** in both directions: the initiator sends nothing more until `confirm_r` checks out, and the
  responder accepts no data until `confirm_i` checks out.
- **Fresh ECDH keys** mean a recording of the session cannot be decrypted later, even by someone who sees the QR
  afterwards.
- The whole handshake has a 15-second timeout, and the responder refuses an expired or already-used offer.

## Records

```
length (4, big-endian, = ciphertext + 16) | AES-256-GCM(ciphertext | tag)
nonce = direction (4: 1 = initiator→responder, 2 = responder→initiator) | counter (8, big-endian)
AAD   = the 4 length bytes
plaintext = type (1) | payload (≤ 64 KiB)
```

- Each direction has its own key and counter. The reader decrypts with the counter it *expects next*, so a dropped,
  replayed, reordered or altered record fails authentication; the channel is then marked broken and the transfer stops.
- Lengths outside `17 … 64 KiB + 17` are refused before reading the body. Counter overflow closes the connection.
- Types: `Close 0x01`, `Abort 0x02`, `Header 0x10`, `Chunk 0x11`, `End 0x12`, `Ack 0x13`.

## Archive transfer

`ArchiveTransfer.SendAsync` / `ReceiveAsync`:

1. `Header` — JSON `{ bytes, sha256, manifest, sender }`, where `manifest` is the archive's own manifest (collections,
   counts, per-collection hashes) and `sender` the sending device's name (same rules as a pairing-code name). The
   receiver refuses a malformed header (missing hash or manifest), one over its size limit, or one the user declines
   (`accept` callback). Otherwise it answers `Ack { ok: true, message: "ready" }`.
2. The sender waits up to 5 minutes for that answer and sends nothing of the save before it.
3. `Chunk` × n — 64 KiB each (never empty), written to a temporary `.part` file while hashing.
4. `End`.
5. The receiver checks: byte count, SHA-256 (constant-time compare), `DatabaseArchive.Verify` (zip structure,
   per-collection hashes, BSON), and that the verified manifest matches the announced one in every field the user was
   shown (format, version, platform, database, reason, creation time, collections). Then it renames the file
   and sends `Ack { ok: true }`. On any failure it sends `Ack { ok: false, message }` and deletes the partial file.

Each step has a 60-second idle timeout. A cancelled send or receive marks the channel broken, since a record may be
half written or read. Importing is not part of the transfer: the caller shows the confirmation
screen and calls `DatabaseArchive.ImportAsync`, which backs up first.

## Sharing modes

### v1: whole save, replace

The receiving device's save is replaced by the sender's, after a backup. Works PC ↔ Android in both directions, because
the archive format is the same on every platform. This is v1 because:

- It is exactly what the archive format already guarantees (complete, verified, restorable).
- There are no merge decisions to explain to the user; one backup undoes it.
- The server data has many cross-collection references (accounts, players, inventory, characters, guilds, mail);
  a partial copy that gets one of them wrong produces a save that loads but misbehaves.

### Later: copy one account

Copy one player's data (by `uid`) into another save without touching other accounts. Rules to settle before building:

- Copy the documents keyed by that `uid` in `accounts`, `players`, `inventory`, `characters` and the other per-player
  collections; never copy shared/global collections.
- **uid conflict**: if the target save already has that `uid`, offer *replace that account* (backup first) or *cancel*;
  never merge two players' inventories field by field.
- **Username conflict** with a different `uid`: ask for a new username, or cancel.
- Guild membership, friends and mail that point to players missing on the target are dropped on copy and listed in the
  result.
- Same transport and confirmation screen as v1; only the archive contents and the import step differ.

## Threat model

| Threat | Handling |
| --- | --- |
| Someone on the same Wi-Fi watches traffic | AES-256-GCM with keys from fresh ECDH; nothing readable |
| Someone on the network connects first | Cannot finish the handshake without the QR secret; the code is spent only by a completed handshake |
| A crafted QR pointing elsewhere | Only local-network addresses are accepted |
| Another device impersonates the receiver | Fingerprint in the QR must match the receiver's key |
| Tampering, replay, reordering of records | Authenticated encryption with expected counters; transfer stops |
| Corrupted or truncated archive | Size, SHA-256 and archive verification before anything is kept |
| Huge or malicious archive | Receiver's size limit, record size limit, archive importer's own limits |
| Open port left behind | Listener only while the code is shown, one connection, closed on finish/expiry/error |
| Wrong save imported by mistake | Confirmation screen with source device and counts; backup before import |
| QR photographed by a bystander | 5-minute single-use code; confirmation on the receiving screen |

Out of scope for v1: transfers over the internet, relays, NAT traversal, and devices on different networks (guest
Wi-Fi or client isolation that blocks device-to-device traffic). The error message should suggest connecting both
devices to the same network.

## Platform notes

**Android (launcher + Termux server)**
- The launcher scans the QR with the camera (ML Kit or the system code scanner, so no camera permission is held
  permanently) and passes the text to the local server.
- Plain LAN sockets need only the `INTERNET` permission today; newer Android releases are adding a local network
  permission, so the launcher should be ready to request it and explain why. Not verified on a device yet.
- The server running in Termux binds the ephemeral listener; the launcher shows the code returned by the server.
  Listen on the Wi-Fi interface's addresses only, never on `0.0.0.0` beyond the lifetime of the code.

**PC (Windows)**
- Binding a new listener can trigger a Windows Defender Firewall prompt the first time. The dbtool page should say so
  before showing the QR. Allow on *Private networks* only.
- The PC lists its LAN IPv4/IPv6 addresses in the code (up to 8); the phone tries them in order.

## Tests

`dotnet AscNet.Test.dll --p2p-only` (also in `server-ci.yml`) covers: code round trip and strict parsing (expired,
far-future, wrong prefix, truncated, extra bytes, bad characters, garbled expiry, version 2, zero addresses); loopback
TCP round trip with full-size and empty records; wrong secret (both sides fail); wrong fingerprint (scanner refuses);
altered hello and confirmation; altered, replayed, reordered and dropped records; single-use offers; expired offers;
transfer of a real `.ildb` built with `DatabaseArchive` arriving byte-identical; oversize and declined transfers
leaving no file.
