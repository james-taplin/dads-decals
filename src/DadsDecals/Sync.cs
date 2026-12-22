using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using Newtonsoft.Json;
using UnityEngine;
using UnityModManagerNet;

namespace DadsDecals
{
    public enum SyncRole
    {
        /// <summary>Single player, or Multiplayer isn't installed: everything works as before.</summary>
        Offline,
        /// <summary>Hosting a multiplayer game: our layouts are the authority and get sent to guests.</summary>
        Host,
        /// <summary>A guest of a host running a compatible Dad's Decals: we show (and can edit) the host's layouts.</summary>
        Client,
        /// <summary>A guest whose host has no (or an incompatible) Dad's Decals: decals stay on this screen.</summary>
        LocalOnly,
    }

    /// <summary>What the host did with a guest's edit.</summary>
    public enum EditResult { Taken, Outdated, Refused }

    /// <summary>
    /// Multiplayer sync state, with no Multiplayer types in it. The network side lives in
    /// DadsDecals.Multiplayer.dll, which is only loaded when the Multiplayer mod is installed and
    /// talks to us through the delegates and methods here. In Offline everything is a no-op.
    ///
    /// The host is the authority. Everyone edits their own copy; between gestures the change goes
    /// to the host (guests) or straight out to the guests (host). Each side merges what it receives
    /// with its own unsent changes (LayoutMerge), so people can work on one car at the same time.
    /// The host stamps who placed new decals, bumps the car's version and sends the result to all.
    ///
    /// Layouts travel in "wire form": every image decal carries the SHA-1 of its picture. In memory
    /// (and in saves) the hash is only kept when the picture isn't our own file of that name.
    /// </summary>
    public static class Sync
    {
        /// <summary>Bumped when the messages change shape; guests on a different protocol go local-only.</summary>
        public const int Protocol = 3;

        /// <summary>Largest picture (PNG file size) that can be shared in multiplayer.</summary>
        public const int MaxImageBytes = 2 * 1024 * 1024;
        /// <summary>Largest width or height of a shared picture (a small PNG can unpack to a huge texture).</summary>
        public const int MaxImageSide = 4096;
        /// <summary>Largest layout a guest may send for one car (characters of JSON).</summary>
        public const int MaxLayoutChars = 512 * 1024;

        public static SyncRole Role { get; private set; } = SyncRole.Offline;
        /// <summary>One line for the panel, e.g. "hosting; 2 guests with Dad's Decals".</summary>
        public static string Status { get; set; } = "";
        /// <summary>A short message for the player (rejected edit, picture too big...), shown in the panel.</summary>
        public static string Notice { get; private set; } = "";
        private static float noticeUntil;

        public static string ModVersion => Main.Mod.Info.Version + VersionSuffix;
        private static string VersionSuffix
        {
            get
            {
                var info = typeof(Sync).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
                var dash = info.IndexOf('-');
                var plus = info.IndexOf('+');
                return dash < 0 ? "" : info.Substring(dash, (plus < 0 ? info.Length : plus) - dash);
            }
        }

        // What the host allows this guest (from Welcome / Permissions).
        public static bool GuestsCanEdit { get; private set; } = true;
        public static bool Blocked { get; private set; }

        /// <summary>Guests can't place or edit when the host set "view only" or blocked them.</summary>
        public static bool ReadOnly => Role == SyncRole.Client && (!GuestsCanEdit || Blocked);

        public static string ReadOnlyReason =>
            Blocked ? "The host has blocked you from placing decals in this game, so you can only look."
                    : "The host has set decals to view only for guests, so you can only look.";

        /// <summary>Host: guests with Dad's Decals currently in the game (usernames), for the settings screen.</summary>
        public static readonly List<string> Guests = new List<string>();

        // ---- links to the bridge (set by DadsDecals.Multiplayer) --------------------------------

        /// <summary>Host: send one car's layout (car, version, JSON) to every guest that said hello.</summary>
        public static Action<string, int, string>? BroadcastLayout;
        /// <summary>Guest: send an edit of one car to the host (car, base version, edit number, JSON).</summary>
        public static Action<string, int, int, string>? SendEdit;
        /// <summary>Host: tell every guest what they're allowed to do now.</summary>
        public static Action? PermissionsChanged;

        private static readonly Dictionary<string, int> versions = new Dictionary<string, int>();
        /// <summary>Each car's layout as host and guests last agreed on it (host: last sent; guest: last received), in wire form.</summary>
        private static readonly Dictionary<string, LocoLayout> agreed = new Dictionary<string, LocoLayout>();
        private static readonly HashSet<string> dirty = new HashSet<string>();
        private static float nextPoll, nextSweep;

        // Guest: the edit of each car that's waiting for an answer, and host layouts that arrived
        // mid-gesture and wait until the mouse is let go.
        private sealed class Pending { public int Number, BaseVersion; public float At; public LocoLayout Layout = null!; }
        private static readonly Dictionary<string, Pending> awaiting = new Dictionary<string, Pending>();
        private static int editNumber;
        private static readonly Dictionary<string, (int version, string json, bool force)> deferred = new Dictionary<string, (int, string, bool)>();

        public static void SetRole(SyncRole role, string status)
        {
            if (role != Role) Log($"Role: {Role} -> {role}");
            Role = role;
            Status = status;
            ForgetSession();
            if (role != SyncRole.Client) { GuestsCanEdit = true; Blocked = false; }
            if (role != SyncRole.Host) Guests.Clear();
        }

        private static void ForgetSession()
        {
            versions.Clear();
            agreed.Clear();
            dirty.Clear();
            awaiting.Clear();
            deferred.Clear();
            MissingImages.Clear();
            unshareable.Clear();
        }

        public static void ShowNotice(string message, float seconds = 8f)
        {
            Notice = message;
            noticeUntil = Time.unscaledTime + seconds;
            Log("Notice: " + message);
        }

        public static string CurrentNotice => Time.unscaledTime < noticeUntil ? Notice : "";

        /// <summary>Something changed this car's layout outside a panel gesture (paint-theme swap, block...).</summary>
        public static void MarkDirty(string carGuid)
        {
            if (Role == SyncRole.Host || Role == SyncRole.Client) dirty.Add(carGuid);
        }

        private static bool GestureActive => Input.GetMouseButton(0) || Input.GetMouseButton(1) || GUIUtility.hotControl != 0;

        /// <summary>
        /// Called every frame. Looks for layouts that changed since they were last agreed: the host
        /// broadcasts them, a guest sends them to the host as edits. Only between gestures (no
        /// mouse button down, no slider held), so a drag goes out once, when it ends. The cars being
        /// worked on are checked often; everything else in a slow sweep.
        /// </summary>
        public static void Poll(params TrainCar?[] focus)
        {
            // Multiplayer runs single player through its own server too, so a host with no guests
            // does nothing here; a guest's Hello picks up everything that changed (Snapshot).
            var hosting = Role == SyncRole.Host && BroadcastLayout != null && Guests.Count > 0;
            var guest = Role == SyncRole.Client && SendEdit != null;
            if (!hosting && !guest) return;
            if (Time.unscaledTime < nextPoll) return;
            nextPoll = Time.unscaledTime + 0.3f;
            if (GestureActive) return;

            if (guest)
                foreach (var kv in deferred.ToList())
                {
                    deferred.Remove(kv.Key);
                    ApplyLayout(kv.Key, kv.Value.version, kv.Value.json, kv.Value.force);
                }
            if (guest && ReadOnly) { dirty.Clear(); return; }

            foreach (var car in focus)
                if (car != null && car.logicCar != null) dirty.Add(car.CarGUID);
            if (Time.unscaledTime >= nextSweep)
            {
                nextSweep = Time.unscaledTime + 5f;
                foreach (var l in Main.Layouts.All) dirty.Add(l.CarGuid);
                foreach (var guid in agreed.Keys) dirty.Add(guid);   // layouts that were removed
            }
            foreach (var guid in dirty.ToList())
            {
                if (hosting) SendIfChanged(guid);
                else SendEditIfChanged(guid);
            }
            dirty.Clear();
        }

        private static int VersionOf(string carGuid) => versions.TryGetValue(carGuid, out var v) ? v : 0;
        private static LocoLayout? AgreedOn(string carGuid) => agreed.TryGetValue(carGuid, out var l) ? l : null;

        /// <summary>A copy of a layout to compare or send: every image decal with its picture's hash filled in.</summary>
        private static LocoLayout ToWire(LocoLayout? layout, string carGuid)
        {
            if (layout == null) return new LocoLayout { CarGuid = carGuid };
            DecalPlacement Wire(DecalPlacement d)
            {
                var c = d.Clone();
                if (c.Kind == DecalKind.Image && c.ImageHash.Length == 0) c.ImageHash = LocalHash(c.Image) ?? "";
                return c;
            }
            return new LocoLayout
            {
                CarGuid = carGuid,
                CarId = layout.CarId,
                LiveryId = layout.LiveryId,
                LinkToPaint = layout.LinkToPaint,
                CurrentTheme = layout.CurrentTheme,
                Decals = layout.Decals.Select(Wire).Where(Sound).ToList(),
                ByTheme = layout.ByTheme.ToDictionary(kv => kv.Key, kv => kv.Value.Select(Wire).Where(Sound).ToList()),
            };
        }

        /// <summary>Reads a layout another player sent. Null if it's unreadable; decals that make no sense are left out.</summary>
        private static LocoLayout? Parse(string carGuid, string json)
        {
            LocoLayout? layout;
            try { layout = JsonConvert.DeserializeObject<LocoLayout>(json); }
            catch (Exception e) { Log($"Unreadable layout for {carGuid}: {e.Message}"); return null; }
            if (layout?.Decals == null) return null;
            layout.CarGuid = carGuid;
            layout.CarId ??= "";
            layout.LiveryId ??= "";
            layout.CurrentTheme ??= "";
            layout.ByTheme ??= new Dictionary<string, List<DecalPlacement>>();
            var bad = layout.Decals.RemoveAll(d => !Sound(d));
            foreach (var key in layout.ByTheme.Keys.ToList())
                if (layout.ByTheme[key] == null) layout.ByTheme.Remove(key);
                else bad += layout.ByTheme[key].RemoveAll(d => !Sound(d));
            if (bad > 0) Log($"Left out {bad} broken decal(s) on {layout.CarId}");
            return layout;
        }

        private static bool Sound(DecalPlacement? d)
        {
            static bool Numbers(float[]? a, int n, float limit) => a != null && a.Length == n && a.All(v => Math.Abs(v) <= limit);   // false for NaN
            if (d == null || string.IsNullOrEmpty(d.Id)) return false;
            d.PlacedBy ??= "";
            d.Image ??= "";
            d.ImageHash ??= "";
            d.Anchor ??= "";
            d.PairId ??= "";
            if (d.ImageHash.Length > 0 && !IsHash(d.ImageHash)) return false;
            // The key becomes a file path under Decals/: never let it point anywhere else.
            if (d.Image.Contains("..") || d.Image.Contains(":") || d.Image.StartsWith("/") || d.Image.StartsWith("\\")
                || d.Image.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return false;
            if (d.Kind == DecalKind.Text)
            {
                if (d.Text == null || d.Text.Text == null || d.Text.Text.Length > 10000 || !(d.Text.Outline >= 0 && d.Text.Outline <= 1)
                    || !Numbers(d.Text.Color, 4, 100) || !Numbers(d.Text.OutlineColor, 4, 100)) return false;
                d.Text.Font ??= "Arial";
                d.Text.Align ??= "center";
            }
            else if (d.Kind != DecalKind.Image) return false;
            return Numbers(d.Position, 3, 1000) && Numbers(d.Rotation, 4, 2) && Numbers(d.Size, 3, 100)
                && Numbers(d.Tint, 4, 100) && Numbers(d.GrimeColor, 4, 100)
                && Numbers(new[] { d.Angle, d.Opacity, d.WrapAngle, d.Smoothness, d.Metallic, d.Grime, d.GrimeSeed, d.Chipping, d.ChipSeed, d.Glow }, 10, 100000);
        }

        /// <summary>Makes our copy of a car match <paramref name="wire"/>, keeping selections and undo history useful.</summary>
        private static void TakeOver(string carGuid, LocoLayout before, LocoLayout wire)
        {
            // Our own files don't need their hash kept.
            var mine = ToWire(wire, carGuid);
            foreach (var d in AllDecals(mine))
                if (d.ImageHash.Length > 0 && LocalHash(d.Image) == d.ImageHash) d.ImageHash = "";
            Undo.Rebase(carGuid, before.Decals, wire.Decals);
            LayoutMerge.Into(Main.Layouts.Get(carGuid) ?? Main.Layouts.Put(new LocoLayout { CarGuid = carGuid }, keepUndo: true), mine);
            NoteMissing(mine);
            var car = FindCar(carGuid);
            if (car != null) DecalRenderer.Ensure(car);
        }

        // ---- host side ------------------------------------------------------------------------

        private static void SendIfChanged(string carGuid, bool always = false)
        {
            var layout = ToWire(Main.Layouts.Get(carGuid), carGuid);
            if (!always && LayoutMerge.Same(layout, AgreedOn(carGuid) ?? new LocoLayout())) return;
            NoteUnshareable(layout);
            agreed[carGuid] = layout;
            versions[carGuid] = VersionOf(carGuid) + 1;
            BroadcastLayout?.Invoke(carGuid, versions[carGuid], JsonConvert.SerializeObject(layout));
            Log($"Sent {layout.CarId} ({layout.Decals.Count} decals) v{versions[carGuid]}");
        }

        /// <summary>
        /// Every car's layout, for a guest who just said hello. Call this before adding the new guest
        /// to the broadcast list: unsent changes go to the existing guests first, so everyone ends up
        /// on the same version.
        /// </summary>
        public static List<(string carGuid, int version, string json)> Snapshot()
        {
            if (Role != SyncRole.Host) return new List<(string, int, string)>();
            foreach (var guid in Main.Layouts.All.Select(l => l.CarGuid).Concat(agreed.Keys).Distinct().ToList())
                SendIfChanged(guid);
            foreach (var layout in Main.Layouts.All) NoteMissing(layout);
            return agreed.Where(kv => !kv.Value.IsEmpty)
                .Select(kv => (kv.Key, VersionOf(kv.Key), JsonConvert.SerializeObject(kv.Value))).ToList();
        }

        /// <summary>The host's layout of a car as last sent, for the answer to an edit that wasn't taken.</summary>
        public static (int version, string json) Current(string carGuid) =>
            (VersionOf(carGuid), JsonConvert.SerializeObject(AgreedOn(carGuid) ?? new LocoLayout { CarGuid = carGuid }));

        /// <summary>
        /// Host: a guest's edit of one car. Taken: it's merged and broadcast to everyone, the sender
        /// included. Outdated: someone else's change got in first, so the guest gets the newer layout,
        /// merges and sends again. Otherwise <paramref name="reason"/> says why not.
        /// </summary>
        public static EditResult HostReceiveEdit(string username, string carGuid, int baseVersion, string json, out string reason)
        {
            reason = "";
            if (Role != SyncRole.Host) reason = "the host isn't hosting any more";
            else if (IsBlocked(username)) reason = "the host has blocked you from placing decals";
            else if (!Main.Settings.GuestsCanEdit) reason = "the host has set decals to view only";
            else if (json.Length > MaxLayoutChars) reason = "there's too much on that car to share";
            else if (FindCar(carGuid) == null) reason = "that car isn't there any more";
            if (reason.Length > 0) return EditResult.Refused;
            if (baseVersion != VersionOf(carGuid)) return EditResult.Outdated;
            var incoming = Parse(carGuid, json);
            if (incoming == null) { reason = "it couldn't be read"; return EditResult.Refused; }

            // Who placed what: existing decals keep their owner, new ones belong to the sender.
            var before = ToWire(Main.Layouts.Get(carGuid), carGuid);
            var owners = AllDecals(before).GroupBy(d => d.Id).ToDictionary(g => g.Key, g => g.First().PlacedBy);
            var added = 0;
            foreach (var d in AllDecals(incoming))
            {
                if (owners.TryGetValue(d.Id, out var owner)) d.PlacedBy = owner;
                else { d.PlacedBy = username; added++; }
            }

            // The host may have changed this car since the last send (or be dragging something on it now).
            TakeOver(carGuid, before, LayoutMerge.ThreeWay(AgreedOn(carGuid), null, before, incoming));
            Log($"Edit from {username} on {incoming.CarId}: {incoming.Decals.Count} decals ({added} new)");
            SendIfChanged(carGuid, always: true);   // always: the guest is waiting for an answer
            return EditResult.Taken;
        }

        public static bool IsBlocked(string username) =>
            Main.Settings.BlockedPlayers.Any(b => string.Equals(b, username, StringComparison.OrdinalIgnoreCase));

        /// <summary>Host settings changed in UMM (guests can edit / blocked list): apply and tell the guests.</summary>
        public static void HostSettingsChanged()
        {
            if (Role != SyncRole.Host) return;
            foreach (var name in Main.Settings.BlockedPlayers) RemoveDecalsBy(name);
            PermissionsChanged?.Invoke();
        }

        /// <summary>Removes every decal a player placed (they've been blocked).</summary>
        public static int RemoveDecalsBy(string username)
        {
            var removed = 0;
            foreach (var layout in Main.Layouts.All.ToList())
            {
                var n = layout.Decals.RemoveAll(d => string.Equals(d.PlacedBy, username, StringComparison.OrdinalIgnoreCase));
                foreach (var list in layout.ByTheme.Values)
                    n += list.RemoveAll(d => string.Equals(d.PlacedBy, username, StringComparison.OrdinalIgnoreCase));
                if (n == 0) continue;
                removed += n;
                Undo.Forget(layout.CarGuid);
                MarkDirty(layout.CarGuid);
            }
            if (removed > 0)
            {
                Interaction.Instance?.Deselect();
                Log($"Removed {removed} decal(s) placed by {username}");
            }
            return removed;
        }

        // ---- guest side -----------------------------------------------------------------------

        public static void SetPermissions(bool guestsCanEdit, bool blocked, bool announce = true)
        {
            var wasReadOnly = ReadOnly;
            GuestsCanEdit = guestsCanEdit;
            Blocked = blocked;
            if (ReadOnly && !wasReadOnly) Interaction.Instance?.StopAll();
            if (!announce) { Log($"Permissions: guests can edit {guestsCanEdit}, blocked {blocked}"); return; }
            if (ReadOnly && !wasReadOnly)
            {
                // Changes the host hasn't seen yet won't be taken any more, so show what the host has.
                foreach (var guid in Main.Layouts.All.Select(l => l.CarGuid).ToList())
                {
                    var mine = ToWire(Main.Layouts.Get(guid), guid);
                    var theirs = AgreedOn(guid) ?? new LocoLayout { CarGuid = guid };
                    if (!LayoutMerge.Same(mine, theirs)) TakeOver(guid, mine, theirs);
                }
                ShowNotice(ReadOnlyReason);
            }
            else if (!ReadOnly && wasReadOnly) ShowNotice("The host now lets you place and edit decals.");
            Log($"Permissions: guests can edit {guestsCanEdit}, blocked {blocked}");
        }

        /// <summary>About to say hello to a host: forget whatever was loaded locally; the host's layouts follow.</summary>
        public static void BeginGuestSession()
        {
            ForgetSession();
            Main.Layouts.Clear();
        }

        private static void SendEditIfChanged(string carGuid)
        {
            if (awaiting.TryGetValue(carGuid, out var wait))
            {
                if (Time.unscaledTime - wait.At < 10f) return;   // one edit in flight per car
                awaiting.Remove(carGuid);
                Log($"No answer to an edit of {carGuid} for 10 s");
            }
            // No layout at all means we never had one, not that it was cleared (that leaves an empty one).
            var mine = Main.Layouts.Get(carGuid);
            if (mine == null) return;
            var layout = ToWire(mine, carGuid);
            if (LayoutMerge.Same(layout, AgreedOn(carGuid) ?? new LocoLayout())) return;
            NoteUnshareable(layout);

            var number = ++editNumber;
            var baseVersion = VersionOf(carGuid);
            awaiting[carGuid] = new Pending { Number = number, BaseVersion = baseVersion, At = Time.unscaledTime, Layout = layout };
            Log($"Sending edit {number} of {layout.CarId} ({layout.Decals.Count} decals) on v{baseVersion}");
            SendEdit!(carGuid, baseVersion, number, JsonConvert.SerializeObject(layout));
        }

        /// <summary>
        /// Guest: a layout from the host. Older versions than the one we hold are ignored (packets can
        /// arrive out of order). Changes we've made since are kept on top, and go to the host next.
        /// <paramref name="force"/>: an edit was refused, so go back to exactly what the host has.
        /// </summary>
        public static void ApplyLayout(string carGuid, int version, string json, bool force = false)
        {
            var have = VersionOf(carGuid);
            if (!force && version <= have) return;
            if (GestureActive)
            {
                // Don't pull the decal out from under a drag; apply when the mouse is let go.
                if (deferred.TryGetValue(carGuid, out var d))
                {
                    force |= d.force;
                    if (d.version > version) (version, json) = (d.version, d.json);
                }
                deferred[carGuid] = (version, json, force);
                return;
            }
            // A refusal can be overtaken by a newer layout; then that's what we go back to.
            var incoming = force && version < have ? ToWire(AgreedOn(carGuid), carGuid) : Parse(carGuid, json);
            if (incoming == null) return;
            version = Math.Max(version, have);

            awaiting.TryGetValue(carGuid, out var wait);
            var before = ToWire(Main.Layouts.Get(carGuid), carGuid);
            var result = force ? incoming : LayoutMerge.ThreeWay(AgreedOn(carGuid), wait?.Layout, before, incoming);
            versions[carGuid] = version;
            agreed[carGuid] = incoming;
            if (wait != null && (force || version > wait.BaseVersion)) awaiting.Remove(carGuid);
            TakeOver(carGuid, before, result);
            Log($"Received {incoming.CarId} ({incoming.Decals.Count} decals) v{version}{(force ? " (edit undone)" : "")}");
        }

        /// <summary>Guest: someone else changed the car before our edit got there. Merge and send again.</summary>
        public static void EditOutdated(string carGuid, int number, int version, string json)
        {
            ApplyLayout(carGuid, version, json);
            // If the newer layout reached us before this answer, there's nothing left to wait for.
            if (awaiting.TryGetValue(carGuid, out var wait) && wait.Number == number && VersionOf(carGuid) >= version) awaiting.Remove(carGuid);
            MarkDirty(carGuid);
        }

        private static IEnumerable<DecalPlacement> AllDecals(LocoLayout l) => l.Decals.Concat(l.ByTheme.Values.SelectMany(x => x));

        private static TrainCar? FindCar(string carGuid) =>
            UnityEngine.Object.FindObjectsOfType<TrainCar>().FirstOrDefault(c => c.logicCar != null && c.CarGUID == carGuid);

        // ---- pictures ---------------------------------------------------------------------------
        //
        // A decal names its picture by key (path under Decals/) and, when it isn't our own file, by
        // the SHA-1 of the PNG. Those pictures are fetched by hash and kept as
        // Decals/_Multiplayer/<hash>.png, so they still work after the game is saved and reloaded,
        // and two players can have different pictures with the same name.

        public const string CacheFolder = "_Multiplayer";

        /// <summary>Pictures we still need (hash -> key), for the bridge, the log and the debug zip.</summary>
        public static readonly Dictionary<string, string> MissingImages = new Dictionary<string, string>();

        private static readonly Dictionary<string, string> loadedPictures = new Dictionary<string, string>();   // hash -> library key, "" = not available
        private static readonly Dictionary<string, string> pathByHash = new Dictionary<string, string>();
        private static readonly Dictionary<string, (float checkedAt, DateTime stamp, string? hash)> hashCache =
            new Dictionary<string, (float, DateTime, string?)>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> unshareable = new HashSet<string>();

        private static string CachePath(string hash) => Path.Combine(Main.DecalsDir, CacheFolder, hash + ".png");
        private static string PathOf(string key) => Path.Combine(Main.DecalsDir, key.Replace('/', Path.DirectorySeparatorChar));

        /// <summary>The library key to draw for a decal: another player's picture if it has one and we've got it, else our own file.</summary>
        public static string ResolveImage(DecalPlacement d)
        {
            if (d.ImageHash.Length == 0) return d.Image;
            if (!loadedPictures.TryGetValue(d.ImageHash, out var key))
            {
                key = "";
                if (IsHash(d.ImageHash) && File.Exists(CachePath(d.ImageHash)))
                {
                    Main.Library.LoadOne(CachePath(d.ImageHash));
                    var cached = $"{CacheFolder}/{d.ImageHash}.png";
                    if (Main.Library.TryGet(cached, out _)) key = cached;
                }
                loadedPictures[d.ImageHash] = key;
            }
            return key.Length > 0 ? key : d.Image;
        }

        /// <summary>The library was reloaded: other players' pictures load again when next drawn.</summary>
        public static void ForgetLoadedPictures()
        {
            loadedPictures.Clear();
            hashCache.Clear();
        }

        /// <summary>SHA-1 of our own file at this key, or null if we have none. The disk is checked at most every 5 s per picture.</summary>
        private static string? LocalHash(string key)
        {
            if (key.Length == 0) return null;
            var known = hashCache.TryGetValue(key, out var c);
            if (known && Time.unscaledTime - c.checkedAt < 5f) return c.hash;
            var path = PathOf(key);
            string? hash = null;
            var stamp = default(DateTime);
            try
            {
                if (File.Exists(path))
                {
                    stamp = File.GetLastWriteTimeUtc(path);
                    hash = known && c.hash != null && c.stamp == stamp ? c.hash : Sha1(File.ReadAllBytes(path));
                    pathByHash[hash] = path;
                }
            }
            catch (IOException) { hash = known ? c.hash : null; }   // being saved by an image editor, say
            hashCache[key] = (Time.unscaledTime, stamp, hash);
            return hash;
        }

        private static string Sha1(byte[] bytes)
        {
            using var sha = SHA1.Create();
            return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        private static bool IsHash(string h) => h.Length == 40 && h.All(ch => (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f'));

        /// <summary>Remembers the pictures this layout uses that we have to ask for.</summary>
        private static void NoteMissing(LocoLayout layout)
        {
            foreach (var d in AllDecals(layout))
            {
                if (d.Kind != DecalKind.Image || d.ImageHash.Length == 0 || MissingImages.ContainsKey(d.ImageHash)) continue;
                if (File.Exists(CachePath(d.ImageHash)) || LocalHash(d.Image) == d.ImageHash) continue;
                MissingImages[d.ImageHash] = d.Image;
                Log($"Need picture {d.Image} ({d.ImageHash.Substring(0, 8)})");
            }
        }

        /// <summary>Tells the player (once per picture) when one of theirs can't be sent to the others.</summary>
        private static void NoteUnshareable(LocoLayout layout)
        {
            foreach (var d in AllDecals(layout))
            {
                if (d.Kind != DecalKind.Image || d.ImageHash.Length == 0 || LocalHash(d.Image) != d.ImageHash) continue;
                if (unshareable.Contains(d.Image) || Shareable(PathOf(d.Image))) continue;
                unshareable.Add(d.Image);
                ShowNotice($"\"{d.Image}\" is over {MaxImageBytes / (1024 * 1024)} MB or {MaxImageSide} pixels, so players who don't have it won't see it. Use a smaller PNG.");
            }
        }

        private static bool Shareable(string path)
        {
            if (new FileInfo(path).Length > MaxImageBytes) return false;
            var head = new byte[24];
            using var f = File.OpenRead(path);
            return f.Read(head, 0, head.Length) == head.Length && ReasonablePng(head);
        }

        /// <summary>A PNG by its header, and not wider or higher than MaxImageSide.</summary>
        private static bool ReasonablePng(byte[] b)
        {
            if (b.Length < 24 || b[0] != 0x89 || b[1] != (byte)'P' || b[2] != (byte)'N' || b[3] != (byte)'G') return false;
            long Side(int at) => ((long)b[at] << 24) | ((long)b[at + 1] << 16) | ((long)b[at + 2] << 8) | b[at + 3];
            return Side(16) >= 1 && Side(16) <= MaxImageSide && Side(20) >= 1 && Side(20) <= MaxImageSide;
        }

        /// <summary>The PNG bytes for a hash, if a layout uses that picture, we have it and it can be shared.</summary>
        public static byte[]? ImageBytes(string hash)
        {
            if (!IsHash(hash)) return null;
            var path = File.Exists(CachePath(hash)) ? CachePath(hash) : pathByHash.TryGetValue(hash, out var p) ? p : null;
            if (path == null || !File.Exists(path) || !Shareable(path)) return null;
            var bytes = File.ReadAllBytes(path);
            return Sha1(bytes) == hash ? bytes : null;
        }

        /// <summary>A whole picture arrived: check it and keep it. Only pictures we asked for are accepted.</summary>
        public static bool StoreImage(string hash, byte[] bytes)
        {
            if (!MissingImages.TryGetValue(hash, out var key)) return false;
            if (bytes.Length > MaxImageBytes || Sha1(bytes) != hash || !ReasonablePng(bytes))
            {
                Log($"Picture {key} ({hash.Substring(0, 8)}) failed its check; ignored");
                return false;
            }
            var path = CachePath(hash);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
            loadedPictures.Remove(hash);
            MissingImages.Remove(hash);
            Log($"Got picture {key} ({hash.Substring(0, 8)}, {bytes.Length / 1024} KB)");
            return true;
        }

        // ---- log for testers ------------------------------------------------------------------

        private static readonly List<string> log = new List<string>();
        public static IReadOnlyList<string> LogLines => log;

        public static void Log(string message)
        {
            var line = $"{DateTime.Now:HH:mm:ss} {message}";
            log.Add(line);
            if (log.Count > 500) log.RemoveRange(0, log.Count - 500);
            Main.Log.Log("[MP] " + message);
        }

        public static string SaveLog()
        {
            var dir = Path.Combine(Main.Mod.Path, "Diagnostics");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"multiplayer-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            File.WriteAllLines(path, new[]
            {
                $"Dad's Decals {ModVersion}, protocol {Protocol}, role {Role}",
                $"Status: {Status}",
                $"Guests can edit: {(Role == SyncRole.Host ? Main.Settings.GuestsCanEdit : GuestsCanEdit)}, blocked: {Blocked}, blocked list: {string.Join(", ", Main.Settings.BlockedPlayers)}",
                $"Layouts: {Main.Layouts.All.Count()}, missing pictures: {MissingImages.Count}",
                "",
            }.Concat(log));
            return path;
        }

        // ---- loading the bridge ---------------------------------------------------------------

        private static bool bridgeTried;

        /// <summary>
        /// Loads DadsDecals.Multiplayer.dll if the Multiplayer mod is installed and enabled. Called
        /// once from the first Update, after every mod has loaded (Multiplayer's API registers in its Load).
        /// </summary>
        public static void TryLoadBridge()
        {
            if (bridgeTried) return;
            bridgeTried = true;
            var mp = UnityModManager.FindMod("Multiplayer");
            if (mp == null || !mp.Enabled || !mp.Active) return;
            var path = Path.Combine(Main.Mod.Path, "DadsDecals.Multiplayer.dll");
            if (!File.Exists(path))
            {
                Main.Log.Warning("Multiplayer is installed but DadsDecals.Multiplayer.dll is missing; decals won't sync.");
                return;
            }
            try
            {
                var asm = Assembly.LoadFrom(path);
                asm.GetType("DadsDecals.Multiplayer.Bridge", true)!.GetMethod("Init", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null);
                Log($"Multiplayer support loaded (Multiplayer {mp.Info.Version})");
            }
            catch (Exception e)
            {
                Main.Log.LogException("Loading multiplayer support", e);
            }
        }
    }
}
