// Runs one host and several guests, each a separate copy of this program (own AppDomain, so own
// statics), over a fake network with delay and reordering. See SyncSim.csproj.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using DadsDecals;
using DadsDecals.Multiplayer;
using MPAPI;
using MPAPI.Interfaces;
using UnityEngine;

/// <summary>One player's game.</summary>
public class SimPeer : MarshalByRefObject
{
    public static readonly List<object> Components = new List<object>();
    public static readonly List<string> Errors = new List<string>();
    private static readonly List<(byte to, string type, byte[] bytes)> sent = new List<(byte, string, byte[])>();

    public override object? InitializeLifetimeService() => null;

    public void Start(string dir, bool host, string[] cars)
    {
        Main.Mod.Path = dir;
        Directory.CreateDirectory(Main.DecalsDir);
        foreach (var c in cars) TrainCar.All.Add(new TrainCar { CarGUID = c, ID = "L-" + c });
        MultiplayerAPI.Instance.IsHost = host;
        bool Out(byte to, string type, byte[] b) { sent.Add((to, type, b)); return true; }
        if (host) MultiplayerAPI.Server = new IServer { Out = Out };
        else MultiplayerAPI.Client = new IClient { Out = Out };
        Bridge.Init();
    }
    public void Joined(byte id, string name) => MultiplayerAPI.Server!.Players[id] = new SimPlayer { PlayerId = id, Username = name };
    public void Left(byte id) => MultiplayerAPI.Server!.Leave(id);
    public (byte, string, byte[])[] TakeSent() { var a = sent.ToArray(); sent.Clear(); return a; }
    public void Receive(string type, byte[] b, byte from)
    {
        if (from == 255) MultiplayerAPI.Client!.Receive(type, b, null!);
        else if (MultiplayerAPI.Server!.GetPlayer(from) is IPlayer p) MultiplayerAPI.Server.Receive(type, b, p);
    }
    public void Frame(float now, float dt, string focus)
    {
        Time.unscaledTime = now; Time.unscaledDeltaTime = dt;
        Sync.Poll(TrainCar.All.FirstOrDefault(c => c.CarGUID == focus));
        foreach (var c in Components) c.GetType().GetMethod("Update", BindingFlags.NonPublic | BindingFlags.Instance)?.Invoke(c, null);
    }
    public void Hold(bool on) => Input.Held = on;
    public string[] TakeErrors() { var a = Errors.ToArray(); Errors.Clear(); return a; }
    public string[] Log() => Sync.LogLines.ToArray();
    public string Role() => Sync.Role + (Sync.ReadOnly ? " readonly" : "") + " | " + Sync.CurrentNotice;

    private static LocoLayout L(string car) => Main.Layouts.GetOrCreate(TrainCar.All.First(c => c.CarGUID == car));
    public string Place(string car, string text)
    {
        Undo.Record(L(car));
        var d = new DecalPlacement { Kind = DecalKind.Text, Text = new TextSpec { Text = text } };
        L(car).Decals.Add(d);
        return d.Id;
    }
    public string PlaceImage(string car, string key)
    {
        Undo.Record(L(car));
        var d = new DecalPlacement { Image = key };
        L(car).Decals.Add(d);
        return d.Id;
    }
    public bool Move(string car, string id, float x)
    {
        var d = L(car).Decals.FirstOrDefault(o => o.Id == id);
        if (d == null) return false;
        Undo.Record(L(car));
        d.Position = new[] { x, 0.1f, 0.3333333f };
        return true;
    }
    public bool Delete(string car, string id) { Undo.Record(L(car)); return L(car).Decals.RemoveAll(d => d.Id == id) > 0; }
    public void Restack(string car) { Undo.Record(L(car)); L(car).Decals.Reverse(); }
    public void UndoOne(string car) => Undo.UndoStep(L(car));
    public void RedoOne(string car) => Undo.RedoStep(L(car));
    public void ClearCar(string car) { Undo.Record(L(car)); L(car).Decals.Clear(); }
    public void DeleteCar(string car)
    {
        var c = TrainCar.All.First(x => x.CarGUID == car);
        if (Sync.Role != SyncRole.Client) Main.Layouts.OnCarDeleted(c);   // as Patches.cs does
        TrainCar.All.Remove(c);
    }
    public string[] Ids(string car) => Main.Layouts.Get(car)?.Decals.Select(d => d.Id).ToArray() ?? new string[0];
    /// <summary>What the player sees on a car: every decal, in order, with the picture that would be drawn.</summary>
    public string See(string car) => string.Join("\n", (Main.Layouts.Get(car)?.Decals ?? new List<DecalPlacement>()).Select(d =>
    {
        var c = d.Clone(); c.ImageHash = "";
        return Newtonsoft.Json.JsonConvert.SerializeObject(c) + " " + Picture(d);
    }));
    public string Pictures(string car) => string.Join(",", Main.Layouts.Get(car)!.Decals.Select(Picture));
    private static string Picture(DecalPlacement d)
    {
        if (d.Kind != DecalKind.Image) return "";
        var f = Path.Combine(Main.DecalsDir, Sync.ResolveImage(d));
        return File.Exists(f) ? BitConverter.ToString(System.Security.Cryptography.SHA1.Create().ComputeHash(File.ReadAllBytes(f))).Substring(0, 11) : "none";
    }
    public string Owner(string car, string id) => Main.Layouts.Get(car)!.Decals.First(d => d.Id == id).PlacedBy;
    public void Settings(bool guestsCanEdit, string[] blocked)
    {
        Main.Settings.GuestsCanEdit = guestsCanEdit; Main.Settings.BlockedPlayers = blocked.ToList();
        Sync.HostSettingsChanged();
    }
    public string Save() => Main.Layouts.ToJson().ToString();
    public void Load(string json) => Main.Layouts.FromJson(Newtonsoft.Json.Linq.JObject.Parse(json));
    public void RawEdit(string car, int version, string json) =>
        MultiplayerAPI.Client!.SendSerializablePacketToServer(new CarLayoutEditPacket { CarGuid = car, Version = version, Number = 999, Json = json });
    public int Version(string car) => Sync.Current(car).version;
}

public class Game
{
    public readonly SimPeer[] Peers;   // 0 = host
    public readonly bool[] Online;
    public float Now = 100;
    public int Packets;
    public float MaxBurst;             // most bytes to one player in any one second
    private readonly Random rnd;
    private readonly List<(float at, int from, int to, string type, byte[] bytes)> air = new List<(float, int, int, string, byte[])>();
    private readonly Queue<(float at, int to, int bytes)> recent = new Queue<(float, int, int)>();
    public static readonly string Root = Path.Combine(Path.GetTempPath(), "dads-decals-syncsim-" + System.Diagnostics.Process.GetCurrentProcess().Id);
    private static int games;
    public readonly string Dir;
    public string[] Focus;

    public Game(int guests, int seed, params string[] cars)
    {
        rnd = new Random(seed);
        Dir = Path.Combine(Root, (++games).ToString());
        Online = new bool[guests + 1];
        Focus = Enumerable.Repeat(cars[0], guests + 1).ToArray();
        Peers = Enumerable.Range(0, guests + 1).Select(i =>
        {
            var d = AppDomain.CreateDomain("peer" + i, null, AppDomain.CurrentDomain.SetupInformation);
            return (SimPeer)d.CreateInstanceAndUnwrap(typeof(SimPeer).Assembly.FullName, typeof(SimPeer).FullName);
        }).ToArray();
        for (var i = 0; i <= guests; i++) startCars[i] = cars;
        Peers[0].Start(PeerDir(0), true, cars);
        Online[0] = true;
    }
    private readonly Dictionary<int, string[]> startCars = new Dictionary<int, string[]>();
    public string PeerDir(int i) => Path.Combine(Dir, "p" + i);
    public void Join(int i) { Peers[0].Joined((byte)i, "guest" + i); Online[i] = true; Peers[i].Start(PeerDir(i), false, startCars[i]); }
    public void Picture(int i, string key, int kilobytes, int seed, int side = 512)
    {
        var b = new byte[kilobytes * 1024]; new Random(seed).NextBytes(b);
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 13, 10, 26, 10, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 0, 0, (byte)(side >> 8), (byte)side, 0, 0, (byte)(side >> 8), (byte)side }.CopyTo(b, 0);
        var f = Path.Combine(PeerDir(i), "Decals", key);
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        File.WriteAllBytes(f, b);
    }
    public void Run(float seconds, Action? eachFrame = null)
    {
        for (var end = Now + seconds; Now < end;)
        {
            const float dt = 1 / 30f;
            Now += dt;
            foreach (var m in air.Where(m => m.at <= Now).OrderBy(m => m.at).ToList())
            {
                air.Remove(m);
                if (Online[m.to] && Online[m.from]) Peers[m.to].Receive(m.type, m.bytes, (byte)(m.from == 0 ? 255 : m.from));
            }
            eachFrame?.Invoke();
            for (var i = 0; i < Peers.Length; i++)
            {
                if (!Online[i]) continue;
                Peers[i].Frame(Now, dt, Focus[i]);
                foreach (var (to, type, bytes) in Peers[i].TakeSent())
                {
                    Packets++;
                    var target = to == 255 ? 0 : to;
                    recent.Enqueue((Now, target, bytes.Length));
                    air.Add((Now + 0.02f + (float)rnd.NextDouble() * 0.25f, i, target, type, bytes));   // 20-270 ms, so often out of order
                }
                foreach (var e in Peers[i].TakeErrors()) throw new Exception($"peer {i}: {e}");
            }
            while (recent.Count > 0 && recent.Peek().at < Now - 1) recent.Dequeue();
            if (recent.Count > 0) MaxBurst = Math.Max(MaxBurst, recent.GroupBy(r => r.to).Max(g => g.Sum(r => (float)r.bytes)));
        }
    }
    public void Same(string car, string what)
    {
        var host = Peers[0].See(car);
        for (var i = 1; i < Peers.Length; i++)
            if (Online[i] && Peers[i].See(car) != host)
                throw new Exception($"{what}: guest {i} differs on {car}\nhost:\n{host}\nguest:\n{Peers[i].See(car)}\n--- log\n{string.Join("\n", Peers[i].Log().Reverse().Take(25).Reverse())}");
    }
}

public static class Program
{
    private static int failed;
    private static void Test(string name, Action t)
    {
        try { t(); Console.WriteLine("ok    " + name); }
        catch (Exception e) { failed++; Console.WriteLine("FAIL  " + name + "\n      " + (e.InnerException ?? e).Message); }
    }
    private static void Check(bool ok, string what) { if (!ok) throw new Exception(what); }

    public static int Main(string[] args)
    {
        // SyncSim [sessions] [first seed]: with a first seed, only the random sessions run, so
        // several copies can share the work.
        var seeds = args.Length > 0 ? int.Parse(args[0]) : 10;
        var first = args.Length > 1 ? int.Parse(args[1]) : 0;
        if (args.Length < 2) Scenarios();
        Test($"random play, {seeds} sessions: everyone always ends up the same", () =>
        {
            for (var seed = first; seed < first + seeds; seed++)
            {
                var rnd = new Random(seed); var g = new Game(3, 1000 + seed, "A", "B");
                for (var i = 0; i < 4; i++) g.Picture(i, "same.png", 5 + i, i + 1);
                for (var i = 1; i < 4; i++) { g.Join(i); g.Run((float)rnd.NextDouble()); }
                g.Run(2);
                g.Run(25, () =>
                {
                    if (rnd.Next(5) != 0) return;
                    var i = rnd.Next(4); var p = g.Peers[i]; var car = rnd.Next(3) == 0 ? "B" : "A"; g.Focus[i] = car;
                    var ids = p.Ids(car); var id = ids.Length > 0 ? ids[rnd.Next(ids.Length)] : "";
                    switch (rnd.Next(11))
                    {
                        case 0: case 1: case 2: p.Place(car, "t" + rnd.Next(1000)); break;
                        case 3: p.PlaceImage(car, "same.png"); break;
                        case 4: case 5: p.Move(car, id, (float)rnd.NextDouble() * 5); break;
                        case 6: if (id != "") p.Delete(car, id); break;
                        case 7: p.UndoOne(car); break;
                        case 8: p.RedoOne(car); break;
                        case 9: p.Restack(car); break;
                        case 10: p.Hold(rnd.Next(3) == 0); break;
                    }
                });
                foreach (var p in g.Peers) p.Hold(false);
                g.Run(12); g.Same("A", "seed " + seed); g.Same("B", "seed " + seed);
                var n = g.Packets; g.Run(15); Check(g.Packets == n, $"seed {seed}: still chattering ({g.Packets - n} packets)");
            }
        });
        Console.WriteLine(failed == 0 ? "all passed" : failed + " failed");
        return failed;
    }

    private static void Scenarios()
    {
        Test("guest sees the host's decals on joining, and changes both ways", () =>
        {
            var g = new Game(2, 1, "A", "B");
            g.Peers[0].Place("A", "one"); g.Peers[0].Place("B", "two");
            g.Join(1); g.Run(3); g.Same("A", "join"); g.Same("B", "join");
            Check(g.Peers[1].Ids("A").Length == 1, "nothing arrived");
            var id = g.Peers[1].Place("A", "three"); g.Peers[0].Place("A", "four"); g.Run(3); g.Same("A", "edits");
            Check(g.Peers[0].Ids("A").Length == 3, "lost a decal");
            Check(g.Peers[0].Owner("A", id) == "guest1", "wrong owner");
            g.Join(2); g.Run(3); g.Same("A", "late join");
        });
        Test("guest placing quickly loses nothing", () =>
        {
            var g = new Game(1, 2, "A"); g.Join(1); g.Run(3);
            for (var i = 0; i < 25; i++) { g.Peers[1].Place("A", "q" + i); g.Run(0.13f); }
            g.Run(4); g.Same("A", "quick"); Check(g.Peers[0].Ids("A").Length == 25, $"only {g.Peers[0].Ids("A").Length} of 25 survived");
        });
        Test("everyone placing on one car at the same moment keeps everything", () =>
        {
            var g = new Game(3, 3, "A"); for (var i = 1; i < 4; i++) g.Join(i); g.Run(3);
            for (var n = 0; n < 10; n++) { foreach (var p in g.Peers) p.Place("A", "x" + n); g.Run(0.1f); }
            g.Run(8); g.Same("A", "clash"); Check(g.Peers[0].Ids("A").Length == 40, $"only {g.Peers[0].Ids("A").Length} of 40 survived");
        });
        Test("undo only undoes your own work", () =>
        {
            var g = new Game(1, 4, "A"); g.Join(1); g.Run(3);
            g.Peers[0].Place("A", "host"); g.Run(2);
            var mine = g.Peers[1].Place("A", "guest"); g.Run(2);
            g.Peers[0].UndoOne("A"); g.Run(3); g.Same("A", "host undo");
            Check(g.Peers[0].Ids("A").SequenceEqual(new[] { mine }), "the host's undo touched the guest's decal");
            g.Peers[0].RedoOne("A"); g.Run(2); Check(g.Peers[1].Ids("A").Length == 2, "redo");
            g.Peers[1].UndoOne("A"); g.Run(3); g.Same("A", "guest undo");
            Check(g.Peers[0].Ids("A").Length == 1 && g.Peers[0].Ids("A")[0] != mine, "the guest's undo should remove only its decal");
        });
        Test("a drag isn't interrupted, and both changes land", () =>
        {
            var g = new Game(1, 5, "A"); var a = g.Peers[0].Place("A", "a"); g.Join(1); g.Run(3);
            g.Peers[1].Hold(true);
            g.Peers[1].Move("A", a, 1); g.Run(1); var b = g.Peers[0].Place("A", "b"); g.Run(1);
            Check(g.Peers[1].Ids("A").Length == 1, "changed during a drag");
            g.Peers[1].Move("A", a, 2); g.Peers[1].Hold(false); g.Run(3); g.Same("A", "drag");
            Check(g.Peers[0].Ids("A").Length == 2 && g.Peers[0].See("A").Contains("2.0,0.1"), "drag result lost");
        });
        Test("the host dragging doesn't block guests", () =>
        {
            var g = new Game(1, 6, "A"); var a = g.Peers[0].Place("A", "a"); g.Join(1); g.Run(3);
            g.Peers[0].Hold(true); var x = 0f; var n = 0;
            g.Peers[1].Place("A", "b"); g.Run(3, () => { if (n++ % 5 == 0) g.Peers[0].Move("A", a, x += 0.1f); });
            Check(g.Peers[0].Ids("A").Length == 2, "guest blocked by the host's drag");
            g.Peers[0].Hold(false); g.Run(3); g.Same("A", "host drag");
        });
        Test("clear all, restack and delete travel", () =>
        {
            var g = new Game(2, 7, "A"); g.Join(1); g.Join(2); g.Run(3);
            var ids = Enumerable.Range(0, 5).Select(i => g.Peers[1].Place("A", "d" + i)).ToArray(); g.Run(3);
            g.Peers[2].Restack("A"); g.Run(3); g.Same("A", "restack"); Check(g.Peers[0].Ids("A").SequenceEqual(ids.Reverse()), "order");
            g.Peers[1].Delete("A", ids[2]); g.Run(3); g.Same("A", "delete"); Check(g.Peers[0].Ids("A").Length == 4, "delete");
            g.Peers[2].ClearCar("A"); g.Run(3); g.Same("A", "clear"); Check(g.Peers[0].Ids("A").Length == 0, "clear");
        });
        Test("pictures: guest's reaches everyone, same name with different art, survives save and reload", () =>
        {
            var g = new Game(2, 8, "A");
            g.Picture(1, "cat.png", 700, 11); g.Picture(0, "cat.png", 40, 22); g.Picture(2, "only2.png", 1900, 33);
            g.Join(1); g.Join(2); g.Run(3);
            g.Peers[0].PlaceImage("A", "cat.png"); g.Run(1); g.Peers[1].PlaceImage("A", "cat.png"); g.Run(1); g.Peers[2].PlaceImage("A", "only2.png");
            g.Run(60); g.Same("A", "pictures");
            var seen = g.Peers[0].Pictures("A").Split(',');
            Check(seen.Distinct().Count() == 3 && !seen.Contains("none"), "wrong pictures: " + string.Join(",", seen));
            Check(g.MaxBurst < 400 * 1024, $"burst of {g.MaxBurst / 1024:0} KB in a second");
            var again = new Game(1, 9, "A");
            foreach (var f in Directory.GetFiles(Path.Combine(g.PeerDir(0), "Decals"), "*", SearchOption.AllDirectories))
            {
                var to = f.Replace(g.PeerDir(0), again.PeerDir(0)); Directory.CreateDirectory(Path.GetDirectoryName(to)!); File.Copy(f, to);
            }
            again.Peers[0].Load(g.Peers[0].Save());
            Check(again.Peers[0].Pictures("A") == g.Peers[0].Pictures("A"), "pictures lost after reloading the save");
            again.Join(1); again.Run(40); again.Same("A", "after reload");
        });
        Test("oversized pictures aren't sent and don't break anything", () =>
        {
            var g = new Game(1, 10, "A"); g.Picture(1, "big.png", 3000, 1); g.Picture(1, "wide.png", 10, 2, side: 8192); g.Join(1); g.Run(3);
            g.Peers[1].PlaceImage("A", "big.png"); g.Run(1); Check(g.Peers[1].Role().Contains("big.png"), "no notice");
            g.Peers[1].PlaceImage("A", "wide.png"); g.Run(120);
            Check(g.Peers[0].Ids("A").Length == 2 && g.Peers[0].Pictures("A") == "none,none", "sent anyway"); Check(g.Packets < 60, $"{g.Packets} packets");
        });
        Test("view only and blocking", () =>
        {
            var g = new Game(2, 11, "A"); g.Join(1); g.Join(2); g.Run(3);
            g.Peers[1].Place("A", "one"); g.Peers[2].Place("A", "two"); g.Peers[0].Place("A", "host"); g.Run(3);
            g.Peers[1].Place("A", "late"); g.Peers[0].Settings(false, new string[0]); g.Run(4); g.Same("A", "view only");
            Check(g.Peers[1].Role().StartsWith("Client readonly"), "not read only"); Check(g.Peers[0].Ids("A").Length == 3, "late edit got in");
            g.Peers[0].Settings(true, new[] { "GUEST1" }); g.Run(4); g.Same("A", "blocked");
            Check(g.Peers[0].Ids("A").Length == 2, "blocked player's decals should go"); Check(g.Peers[1].Role().StartsWith("Client readonly"), "not blocked");
            Check(!g.Peers[2].Role().Contains("readonly"), "guest2 should be able to edit");
            g.Peers[0].Settings(true, new string[0]); g.Run(2); g.Peers[1].Place("A", "back"); g.Run(3); g.Same("A", "unblocked"); Check(g.Peers[0].Ids("A").Length == 3, "unblocked can't place");
        });
        Test("a car vanishing for a guest doesn't wipe its decals; deleting it on the host does no harm", () =>
        {
            var g = new Game(2, 12, "A", "B"); g.Peers[0].Place("A", "a"); g.Peers[0].Place("B", "b"); g.Join(1); g.Join(2); g.Run(3);
            g.Peers[1].DeleteCar("A"); g.Run(12); Check(g.Peers[0].Ids("A").Length == 1 && g.Peers[2].Ids("A").Length == 1, "wiped");
            g.Peers[0].DeleteCar("B"); g.Run(8); g.Same("B", "deleted"); Check(g.Peers[2].Ids("B").Length == 0, "still there");
        });
        Test("leave and rejoin; another player takes the same id", () =>
        {
            var g = new Game(2, 13, "A"); g.Join(1); g.Run(3); g.Peers[1].Place("A", "a"); g.Run(2);
            g.Online[1] = false; g.Peers[0].Left(1); g.Peers[0].Place("A", "b"); g.Run(2);
            g.Join(2); g.Run(4); g.Same("A", "after leaving"); Check(g.Peers[2].Ids("A").Length == 2, "count");
        });
        Test("a modified client can't break the host", () =>
        {
            var g = new Game(2, 14, "A"); g.Peers[0].Place("A", "a"); g.Join(1); g.Join(2); g.Run(3);
            var good = g.Peers[0].See("A");
            foreach (var json in new[] { "", "null", "[]", "{\"Decals\":null}", "{\"Decals\":[null,{\"Id\":\"x\",\"Position\":[1]},{\"Id\":\"y\",\"Kind\":\"image\",\"Image\":\"../../secret.png\"}]}",
                "{\"Decals\":[{\"Id\":\"n\",\"Angle\":\"NaN\"}]}", new string('x', 600000) })
            { g.Peers[1].RawEdit("A", g.Peers[0].Version("A"), json); g.Run(1); }
            g.Peers[1].RawEdit("nope", 0, "{\"Decals\":[{\"Id\":\"z\"}]}"); g.Run(3); g.Same("A", "junk");
            Check(!g.Peers[0].See("A").Contains("secret") && !g.Peers[0].Save().Contains("nope"), "junk got in");
        });
        Test("idle sessions are quiet", () =>
        {
            var g = new Game(2, 15, "A"); g.Picture(0, "p.png", 20, 1); g.Peers[0].PlaceImage("A", "p.png"); g.Join(1); g.Join(2); g.Run(15); g.Peers[1].Place("A", "x"); g.Run(5);
            var n = g.Packets; g.Run(120); Check(g.Packets == n, $"{g.Packets - n} packets while nothing happened");
        });
    }
}
