using System;
using System.Collections.Generic;
using System.Linq;
using MPAPI;
using MPAPI.Interfaces;
using MPAPI.Types;
using UnityEngine;

namespace DadsDecals.Multiplayer
{
    /// <summary>
    /// The network side of multiplayer sync: handshake, host snapshot, live host
    /// updates, guest edits through the host, permissions and picture transfer. Loaded by
    /// Sync.TryLoadBridge only when the Multiplayer mod is installed and enabled.
    /// </summary>
    public static class Bridge
    {
        private static IServer? server;
        private static IClient? client;
        private static Runner? runner;

        /// <summary>Guests (player ids) who said hello with a matching protocol; only they get layouts.</summary>
        private static readonly HashSet<byte> helloed = new HashSet<byte>();

        public static void Init()
        {
            if (!MultiplayerAPI.IsMultiplayerLoaded)
            {
                Sync.Log("Multiplayer is installed but its API isn't ready; decals won't sync");
                return;
            }
            // Also set in info.json; this covers a Multiplayer build that reads it before we load.
            MultiplayerAPI.Instance.SetModCompatibility(Main.Mod.Info.Id, MultiplayerCompatibility.Client);

            var go = new GameObject("DadsDecals_Multiplayer");
            UnityEngine.Object.DontDestroyOnLoad(go);
            runner = go.AddComponent<Runner>();

            MultiplayerAPI.ServerStarted += OnServerStarted;
            MultiplayerAPI.ServerStopped += OnServerStopped;
            MultiplayerAPI.ClientStarted += OnClientStarted;
            MultiplayerAPI.ClientStopped += OnClientStopped;
            if (MultiplayerAPI.Server != null) OnServerStarted(MultiplayerAPI.Server);
            if (MultiplayerAPI.Client != null) OnClientStarted(MultiplayerAPI.Client);

            OldVersions.Patch();
            Sync.Log($"Multiplayer API {MultiplayerAPI.SupportedApiVersion} (Multiplayer {MultiplayerAPI.MultiplayerVersion}), protocol {Sync.Protocol}");
        }

        // ---- host ------------------------------------------------------------------------------

        private static void OnServerStarted(IServer s)
        {
            server = s;
            client = null;   // in case the host's own client reported in first
            helloed.Clear();
            images.Clear();
            waitingForImage.Clear();
            outboxes.Clear();
            nextImageCheck = 0;
            imageTries.Clear();
            s.RegisterSerializablePacket<HelloPacket>(OnHello);
            s.RegisterSerializablePacket<CarLayoutEditPacket>(OnEdit);
            s.RegisterSerializablePacket<ImageRequestPacket>(OnImageRequestFromGuest);
            s.RegisterSerializablePacket<ImageChunkPacket>(OnImageChunkFromGuest);
            s.OnPlayerDisconnected += OnPlayerDisconnected;
            s.OnPlayerReady += OnPlayerReady;
            Sync.BroadcastLayout = Broadcast;
            Sync.PermissionsChanged = SendPermissionsToAll;
            Sync.SetRole(SyncRole.Host, HostStatus());
        }

        private static void OnServerStopped()
        {
            if (server != null)
            {
                server.OnPlayerDisconnected -= OnPlayerDisconnected;
                server.OnPlayerReady -= OnPlayerReady;
            }
            server = null;
            helloed.Clear();
            outboxes.Clear();
            Sync.BroadcastLayout = null;
            Sync.PermissionsChanged = null;
            Sync.SetRole(SyncRole.Offline, "");
        }

        private static string HostStatus() =>
            helloed.Count == 0
                ? "hosting; no guests with Dad's Decals yet"
                : $"hosting; {helloed.Count} guest(s) with Dad's Decals" +
                  (Main.Settings.GuestsCanEdit ? " can see and place decals" : " can see your decals (view only)");

        private static void RefreshGuests()
        {
            Sync.Guests.Clear();
            if (server == null) return;
            foreach (var id in helloed)
            {
                var p = server.GetPlayer(id);
                if (p != null) Sync.Guests.Add(p.Username);
            }
            Sync.Status = HostStatus();
        }

        private static void OnHello(HelloPacket hello, IPlayer sender)
        {
            if (server == null) return;
            Sync.Log($"Hello from {sender.Username}: Dad's Decals {hello.Version}, protocol {hello.Protocol}");
            server.SendSerializablePacketToPlayer(new WelcomePacket
            {
                Protocol = Sync.Protocol,
                HostVersion = Sync.ModVersion,
                GuestsCanEdit = Main.Settings.GuestsCanEdit,
                Blocked = Sync.IsBlocked(sender.Username),
            }, sender);
            if (hello.Protocol != Sync.Protocol) return;   // they go local-only and tell their player why

            // Snapshot before adding them: pending changes reach the existing guests first.
            var snapshot = Sync.Snapshot();
            helloed.Add(sender.PlayerId);
            foreach (var (carGuid, version, json) in snapshot)
            {
                var packet = new CarLayoutPacket { CarGuid = carGuid, Version = version, Json = json };
                ToGuest(sender.PlayerId, json.Length / 4, p => server!.SendSerializablePacketToPlayer(packet, p));   // about what's left after compression
            }
            Sync.Log($"Sending {snapshot.Count} layout(s) to {sender.Username}");
            RefreshGuests();
        }

        private static void Broadcast(string carGuid, int version, string json)
        {
            if (server == null || helloed.Count == 0) return;
            var packet = new CarLayoutPacket { CarGuid = carGuid, Version = version, Json = json };
            foreach (var id in helloed.ToList())
            {
                var player = server.GetPlayer(id);
                if (player != null) server.SendSerializablePacketToPlayer(packet, player);
            }
        }

        private static void SendPermissionsToAll()
        {
            if (server == null) return;
            foreach (var id in helloed.ToList())
            {
                var player = server.GetPlayer(id);
                if (player == null) continue;
                server.SendSerializablePacketToPlayer(new PermissionsPacket
                {
                    GuestsCanEdit = Main.Settings.GuestsCanEdit,
                    Blocked = Sync.IsBlocked(player.Username),
                }, player);
            }
            Sync.Status = HostStatus();
        }

        private static void OnEdit(CarLayoutEditPacket edit, IPlayer sender)
        {
            if (server == null || !helloed.Contains(sender.PlayerId)) return;
            var result = Sync.HostReceiveEdit(sender.Username, edit.CarGuid, edit.Version, edit.Json, out var reason);
            if (result != EditResult.Taken)
            {
                Sync.Log($"Edit {edit.Number} from {sender.Username} {(result == EditResult.Outdated ? "was outdated; they'll merge and send it again" : "refused: " + reason)}");
                var (version, json) = Sync.Current(edit.CarGuid);
                server.SendSerializablePacketToPlayer(new EditRejectedPacket
                {
                    CarGuid = edit.CarGuid, Version = version, Json = json, Number = edit.Number, Reason = reason,
                }, sender);
                return;
            }
            // Pictures the guest used that we don't have: ask them; we pass them on to whoever asks.
            AskForImages(false, p => server.SendSerializablePacketToPlayer(p, sender));
        }

        private static void OnPlayerDisconnected(IPlayer player)
        {
            // Their id goes to the next player who joins, so forget everything about it.
            if (helloed.Remove(player.PlayerId)) Sync.Log($"{player.Username} left");
            outboxes.Remove(player.PlayerId);
            foreach (var key in images.Keys.Where(k => k.from == player.PlayerId).ToList()) images.Remove(key);
            foreach (var who in waitingForImage.Values) who.Remove(player.PlayerId);
            RefreshGuests();
        }

        private static void OnPlayerReady(IPlayer player)
        {
            if (OldVersions.Pending > 0) runner?.After(10f, () => OldVersions.TellIfStillSilent(server, player, helloed));
        }

        // Host pictures: guests ask for hashes; ones we don't have yet (a guest is still sending
        // them) are queued and sent when they arrive.
        private static readonly Dictionary<string, HashSet<byte>> waitingForImage = new Dictionary<string, HashSet<byte>>();

        private static void OnImageRequestFromGuest(ImageRequestPacket request, IPlayer sender)
        {
            if (server == null || !helloed.Contains(sender.PlayerId)) return;
            foreach (var hash in request.Hashes.Distinct().Take(256))
            {
                var bytes = Sync.ImageBytes(hash);
                if (bytes != null) SendImageToGuest(hash, bytes, sender.PlayerId);
                else if (Sync.MissingImages.ContainsKey(hash))
                {
                    if (!waitingForImage.TryGetValue(hash, out var who)) waitingForImage[hash] = who = new HashSet<byte>();
                    who.Add(sender.PlayerId);
                }
            }
        }

        private static void OnImageChunkFromGuest(ImageChunkPacket chunk, IPlayer sender)
        {
            if (server == null || !helloed.Contains(sender.PlayerId)) return;
            var bytes = Collect(sender.PlayerId, chunk);
            if (bytes == null || !waitingForImage.TryGetValue(chunk.Hash, out var who)) return;
            waitingForImage.Remove(chunk.Hash);
            foreach (var id in who) SendImageToGuest(chunk.Hash, bytes, id);
        }

        private static void SendImageToGuest(string hash, byte[] bytes, byte id)
        {
            foreach (var chunk in Chunks(hash, bytes))
                ToGuest(id, chunk.Bytes.Length, p => server!.SendSerializablePacketToPlayer(chunk, p));
        }

        // ---- pictures and pacing, either way -----------------------------------------------------

        /// <summary>
        /// Bulk data (pictures, the first load of layouts) goes out a little at a time. Multiplayer
        /// doesn't check whether a send worked, and Steam refuses messages once 512 KB is waiting, so
        /// sending a big picture in one go could lose pieces; it would also hold up the game's own traffic.
        /// </summary>
        private sealed class Outbox
        {
            private const float BytesPerSecond = 128 * 1024;
            private readonly Queue<(int bytes, Action send)> queue = new Queue<(int, Action)>();
            private float credit;

            public void Add(int bytes, Action send) => queue.Enqueue((bytes, send));

            public void Clear() => queue.Clear();

            public void Flush(float seconds)
            {
                credit = Math.Min(credit + seconds * BytesPerSecond, BytesPerSecond / 4);
                while (queue.Count > 0 && credit > 0)
                {
                    var (bytes, send) = queue.Dequeue();
                    credit -= bytes;
                    send();
                }
            }
        }

        private static readonly Dictionary<byte, Outbox> outboxes = new Dictionary<byte, Outbox>();   // host: one per guest
        private static readonly Outbox toHost = new Outbox();                                          // guest

        private static void ToGuest(byte id, int bytes, Action<IPlayer> send)
        {
            if (!outboxes.TryGetValue(id, out var box)) outboxes[id] = box = new Outbox();
            box.Add(bytes, () =>
            {
                var player = helloed.Contains(id) ? server?.GetPlayer(id) : null;
                if (player != null) send(player);
            });
        }

        private static IEnumerable<ImageChunkPacket> Chunks(string hash, byte[] bytes)
        {
            var count = Math.Max(1, (bytes.Length + ImageChunkPacket.ChunkSize - 1) / ImageChunkPacket.ChunkSize);
            for (var i = 0; i < count; i++)
            {
                var start = i * ImageChunkPacket.ChunkSize;
                var part = new byte[Math.Min(ImageChunkPacket.ChunkSize, bytes.Length - start)];
                Buffer.BlockCopy(bytes, start, part, 0, part.Length);
                yield return new ImageChunkPacket { Hash = hash, Index = i, Count = count, Bytes = part };
            }
        }

        // Pictures on their way to us, by sender (0 = the host, when we're the guest).
        private static readonly Dictionary<(byte from, string hash), PictureParts> images = new Dictionary<(byte, string), PictureParts>();
        private static readonly Dictionary<string, int> imageTries = new Dictionary<string, int>();
        private static float nextImageCheck;

        /// <summary>Adds one piece; returns the picture when it's complete and good.</summary>
        private static byte[]? Collect(byte from, ImageChunkPacket chunk)
        {
            if (!Sync.MissingImages.ContainsKey(chunk.Hash)) return null;   // not asked for, or we've got it already
            nextImageCheck = Time.unscaledTime + 20f;                       // still arriving
            var key = (from, chunk.Hash);
            if (!images.TryGetValue(key, out var parts))
            {
                if (!PictureParts.Fits(chunk.Count)) return null;
                images[key] = parts = new PictureParts(chunk.Count);
            }
            if (!parts.Add(chunk)) { images.Remove(key); return null; }
            if (!parts.Complete) return null;
            images.Remove(key);
            var bytes = parts.Bytes();
            return Sync.StoreImage(chunk.Hash, bytes) ? bytes : null;
        }

        /// <summary>Asks for pictures we still don't have: new ones at once, and again if nothing has arrived for a while.</summary>
        private static void AskForImages(bool retry, Action<ImageRequestPacket> send)
        {
            var ask = Sync.MissingImages.Keys
                .Where(h => { imageTries.TryGetValue(h, out var n); return n == 0 || (retry && n < 4); }).Take(256).ToList();
            if (ask.Count == 0) return;
            nextImageCheck = Time.unscaledTime + 20f;
            foreach (var h in ask) { imageTries.TryGetValue(h, out var n); imageTries[h] = n + 1; }
            send(new ImageRequestPacket { Hashes = ask });
        }

        // ---- guest -----------------------------------------------------------------------------

        private static float helloSentAt = -1;
        private static bool welcomed;

        private static void OnClientStarted(IClient c)
        {
            if (server != null || MultiplayerAPI.Instance.IsHost) return;   // the host's own client: it already has everything
            client = c;
            helloSentAt = -1;
            welcomed = false;
            images.Clear();
            imageTries.Clear();
            nextImageCheck = 0;
            toHost.Clear();
            c.RegisterSerializablePacket<WelcomePacket>(OnWelcome);
            c.RegisterSerializablePacket<CarLayoutPacket>(OnCarLayout);
            c.RegisterSerializablePacket<EditRejectedPacket>(OnEditRejected);
            c.RegisterSerializablePacket<PermissionsPacket>(OnPermissions);
            c.RegisterSerializablePacket<ImageRequestPacket>(OnImageRequestFromHost);
            c.RegisterSerializablePacket<ImageChunkPacket>(OnImageChunkFromHost);
            Sync.SetRole(SyncRole.Client, "connecting; waiting for the world to load");
            Sync.SetPermissions(false, false, announce: false);   // look only until the host says otherwise
        }

        private static void OnClientStopped()
        {
            if (client == null) return;
            client = null;
            Sync.SendEdit = null;
            toHost.Clear();
            if (server == null) Sync.SetRole(SyncRole.Offline, "");
        }

        /// <summary>Called every frame by the runner.</summary>
        internal static void Tick()
        {
            var retry = Time.unscaledTime >= nextImageCheck;
            if (retry) nextImageCheck = Time.unscaledTime + 20f;
            if (server != null)
            {
                foreach (var box in outboxes.Values) box.Flush(Time.unscaledDeltaTime);
                // The guest who used a picture is asked straight away (OnEdit). If that didn't work, or
                // our own copy has gone missing, ask everyone.
                if (retry && helloed.Count > 0)
                    AskForImages(true, p =>
                    {
                        foreach (var id in helloed)
                        {
                            var player = server.GetPlayer(id);
                            if (player != null) server.SendSerializablePacketToPlayer(p, player);
                        }
                    });
                return;
            }
            if (client == null) return;
            toHost.Flush(Time.unscaledDeltaTime);
            if (welcomed)
            {
                if (Sync.Role == SyncRole.Client) AskForImages(retry, p => client.SendSerializablePacketToServer(p));
                return;
            }
            if (helloSentAt < 0)
            {
                // Hello once our world (and the host's cars) have loaded. IsLoaded alone isn't enough:
                // it's also true at the main menu.
                if (!WorldStreamingInit.IsLoaded || PlayerManager.PlayerTransform == null || UnityEngine.Object.FindObjectOfType<CarSpawner>() == null) return;
                Sync.BeginGuestSession();
                client.SendSerializablePacketToServer(new HelloPacket { Protocol = Sync.Protocol, Version = Sync.ModVersion });
                helloSentAt = Time.unscaledTime;
                Sync.Status = "connected; waiting for the host's decals";
                Sync.Log("Sent hello to the host");
            }
            else if (Time.unscaledTime - helloSentAt > 10f)
            {
                welcomed = true;   // stop waiting
                Sync.SetRole(SyncRole.LocalOnly,
                    "the host doesn't have a compatible Dad's Decals, so decals you place stay on your screen only");
            }
        }

        private static void OnWelcome(WelcomePacket welcome)
        {
            welcomed = true;
            if (welcome.Protocol != Sync.Protocol)
            {
                Sync.SetRole(SyncRole.LocalOnly,
                    $"this server's Dad's Decals ({welcome.HostVersion}) uses a different multiplayer version from yours ({Sync.ModVersion}). " +
                    "Decals you place stay on your screen only; matching versions will fix that");
                return;
            }
            Sync.SendEdit = SendEdit;
            Sync.SetPermissions(welcome.GuestsCanEdit, welcome.Blocked, announce: welcome.Blocked || !welcome.GuestsCanEdit);
            Sync.Status = $"connected; host has Dad's Decals {welcome.HostVersion}";
            Sync.Log($"Welcome from host (Dad's Decals {welcome.HostVersion}); guests can edit {welcome.GuestsCanEdit}, blocked {welcome.Blocked}");
        }

        private static void SendEdit(string carGuid, int baseVersion, int number, string json)
        {
            client?.SendSerializablePacketToServer(new CarLayoutEditPacket { CarGuid = carGuid, Version = baseVersion, Number = number, Json = json });
        }

        private static void OnCarLayout(CarLayoutPacket packet)
        {
            if (Sync.Role == SyncRole.Client) Sync.ApplyLayout(packet.CarGuid, packet.Version, packet.Json);
        }

        private static void OnEditRejected(EditRejectedPacket packet)
        {
            if (Sync.Role != SyncRole.Client) return;
            if (packet.Reason.Length == 0)
            {
                Sync.EditOutdated(packet.CarGuid, packet.Number, packet.Version, packet.Json);
                return;
            }
            Sync.ShowNotice($"Your change wasn't saved: {packet.Reason}.");
            Sync.ApplyLayout(packet.CarGuid, packet.Version, packet.Json, force: true);
        }

        private static void OnPermissions(PermissionsPacket packet)
        {
            if (Sync.Role == SyncRole.Client) Sync.SetPermissions(packet.GuestsCanEdit, packet.Blocked);
        }

        private static void OnImageRequestFromHost(ImageRequestPacket request)
        {
            if (Sync.Role != SyncRole.Client) return;
            foreach (var hash in request.Hashes.Distinct().Take(256))
            {
                var bytes = Sync.ImageBytes(hash);
                if (bytes == null) continue;   // not ours, or too big to share (the player was told)
                foreach (var chunk in Chunks(hash, bytes))
                    toHost.Add(chunk.Bytes.Length, () => client?.SendSerializablePacketToServer(chunk));
            }
        }

        private static void OnImageChunkFromHost(ImageChunkPacket chunk) => Collect(0, chunk);
    }

    /// <summary>Collects a picture's pieces (they can arrive in any order).</summary>
    internal sealed class PictureParts
    {
        private readonly byte[]?[] parts;
        private int received;

        public PictureParts(int count) => parts = new byte[]?[count];

        public static bool Fits(int count) =>
            count >= 1 && count <= (Sync.MaxImageBytes + ImageChunkPacket.ChunkSize - 1) / ImageChunkPacket.ChunkSize;

        public bool Complete => received == parts.Length;

        /// <summary>False if the piece doesn't belong to this picture.</summary>
        public bool Add(ImageChunkPacket chunk)
        {
            if (chunk.Count != parts.Length || chunk.Index < 0 || chunk.Index >= parts.Length) return false;
            if (parts[chunk.Index] == null) received++;
            parts[chunk.Index] = chunk.Bytes;
            return true;
        }

        public byte[] Bytes()
        {
            var all = new byte[parts.Sum(p => p!.Length)];
            var at = 0;
            foreach (var p in parts) { Buffer.BlockCopy(p!, 0, all, at, p!.Length); at += p.Length; }
            return all;
        }
    }

    /// <summary>Frame tick and simple timers for the bridge.</summary>
    internal sealed class Runner : MonoBehaviour
    {
        private readonly List<(float at, Action action)> timers = new List<(float, Action)>();

        public void After(float seconds, Action action) => timers.Add((Time.unscaledTime + seconds, action));

        private void Update()
        {
            try { Bridge.Tick(); }
            catch (Exception e) { Main.Log.LogException("Multiplayer tick", e); }
            for (var i = timers.Count - 1; i >= 0; i--)
            {
                if (Time.unscaledTime < timers[i].at) continue;
                var action = timers[i].action;
                timers.RemoveAt(i);
                try { action(); }
                catch (Exception e) { Main.Log.LogException("Multiplayer timer", e); }
            }
        }
    }
}
