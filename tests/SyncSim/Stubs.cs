// Stand-ins for Unity, UMM, the game, the Multiplayer mod and the parts of Dad's Decals that draw.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace UnityEngine
{
    public class Object
    {
        public static void DontDestroyOnLoad(Object o) { }
        public static T[] FindObjectsOfType<T>() where T : Object => typeof(T) == typeof(TrainCar) ? TrainCar.All.Cast<T>().ToArray() : new T[0];
        public static T? FindObjectOfType<T>() where T : Object => typeof(T) == typeof(CarSpawner) ? (T)(Object)new CarSpawner() : null;
    }
    public class MonoBehaviour : Object { }
    public class GameObject : Object
    {
        public GameObject(string name) { }
        public T AddComponent<T>() where T : new() { var t = new T(); SimPeer.Components.Add(t!); return t; }
    }
    public static class Time { public static float unscaledTime, unscaledDeltaTime; }
    public static class Input { public static bool Held; public static bool GetMouseButton(int b) => Held && b == 0; }
    public static class GUIUtility { public static int hotControl; }
}
namespace UnityModManagerNet
{
    public static class UnityModManager
    {
        public class Info { public string Id = "DadsDecals", Version = "1.0.0"; }
        public class Logger { public void Log(string s) { } public void Warning(string s) { } public void LogException(string s, Exception e) => SimPeer.Errors.Add(s + ": " + e); }
        public class ModEntry { public Info Info = new Info(); public Logger Logger = new Logger(); public string Path = ""; public bool Enabled, Active; }
        public static ModEntry? FindMod(string id) => null;
    }
}
namespace MPAPI.Interfaces.Packets { public interface ISerializablePacket { void Serialize(BinaryWriter w); void Deserialize(BinaryReader r); } }
namespace MPAPI.Types { public enum MultiplayerCompatibility { Undefined, Incompatible, All, Client, Host } }
namespace MPAPI.Interfaces
{
    using Packets;
    public interface IPlayer { byte PlayerId { get; } string Username { get; } string DisplayName { get; } }
    public class SimPlayer : IPlayer { public byte PlayerId { get; set; } public string Username { get; set; } = ""; public string DisplayName => Username; }

    /// <summary>One end of the fake network: packets really are turned into bytes and back.</summary>
    public class Wire
    {
        public Func<byte, string, byte[], bool>? Out;   // (player, type, bytes); player = 255 for the host
        private readonly Dictionary<string, Action<byte[], IPlayer>> handlers = new Dictionary<string, Action<byte[], IPlayer>>();
        protected void Register<T>(Action<T, IPlayer> h) where T : ISerializablePacket, new() =>
            handlers[typeof(T).Name] = (b, p) => { var t = new T(); t.Deserialize(new BinaryReader(new MemoryStream(b))); h(t, p); };
        protected void Send<T>(byte to, T packet) where T : ISerializablePacket
        {
            var m = new MemoryStream();
            packet.Serialize(new BinaryWriter(m));
            Out!(to, typeof(T).Name, m.ToArray());
        }
        public void Receive(string type, byte[] bytes, IPlayer from) { if (handlers.TryGetValue(type, out var h)) h(bytes, from); }
    }
    public class IServer : Wire
    {
        public event Action<IPlayer>? OnPlayerDisconnected, OnPlayerReady;
        public Dictionary<byte, IPlayer> Players = new Dictionary<byte, IPlayer>();
        public IPlayer? GetPlayer(byte id) => Players.TryGetValue(id, out var p) ? p : null;
        public void RegisterSerializablePacket<T>(Action<T, IPlayer> h) where T : ISerializablePacket, new() => Register(h);
        public void SendSerializablePacketToPlayer<T>(T packet, IPlayer p) where T : ISerializablePacket => Send(p.PlayerId, packet);
        public void Leave(byte id) { var p = Players[id]; Players.Remove(id); OnPlayerDisconnected?.Invoke(p); }
    }
    public class IClient : Wire
    {
        public void RegisterSerializablePacket<T>(Action<T> h) where T : ISerializablePacket, new() => Register<T>((t, _) => h(t));
        public void SendSerializablePacketToServer<T>(T packet) where T : ISerializablePacket => Send(255, packet);
    }
}
namespace MPAPI
{
    using Interfaces;
    public class Api { public bool IsHost; public void SetModCompatibility(string id, Types.MultiplayerCompatibility c) { } }
    public static class MultiplayerAPI
    {
        public static bool IsMultiplayerLoaded => true;
        public static Api Instance = new Api();
        public static IServer? Server; public static IClient? Client;
        public static string SupportedApiVersion = "sim", MultiplayerVersion = "sim";
        public static event Action<IServer>? ServerStarted; public static event Action? ServerStopped;
        public static event Action<IClient>? ClientStarted; public static event Action? ClientStopped;
    }
}
public class CarSpawner : UnityEngine.Object { }
public static class WorldStreamingInit { public static bool IsLoaded = true; }
public static class PlayerManager { public static object? PlayerTransform = new object(); }
public class Livery { public string id = "LocoS060"; }
public class TrainCar : UnityEngine.Object
{
    public static List<TrainCar> All = new List<TrainCar>();
    public string CarGUID = "", ID = ""; public object? logicCar = new object(); public Livery? carLivery = new Livery();
}
namespace DadsDecals
{
    public static class DecalRenderer { public static void Ensure(TrainCar c) { } }
    public class Interaction { public static Interaction? Instance; public void StopAll() { } public void Deselect() { } }
    public class DadsSettings { public bool GuestsCanEdit = true; public List<string> BlockedPlayers = new List<string>(); }
    public class DecalLibrary
    {
        private readonly HashSet<string> loaded = new HashSet<string>();
        public void LoadOne(string file) => loaded.Add(file.Substring(Main.DecalsDir.Length + 1).Replace('\\', '/'));
        public bool TryGet(string key, out object? image) { image = null; return loaded.Contains(key); }
    }
    public static class Main
    {
        public static UnityModManagerNet.UnityModManager.ModEntry Mod = new UnityModManagerNet.UnityModManager.ModEntry();
        public static UnityModManagerNet.UnityModManager.Logger Log => Mod.Logger;
        public static LayoutStore Layouts = new LayoutStore();
        public static DadsSettings Settings = new DadsSettings();
        public static DecalLibrary Library = new DecalLibrary();
        public static string DecalsDir => Path.Combine(Mod.Path, "Decals");
    }
}
namespace DadsDecals.Multiplayer
{
    internal static class OldVersions
    {
        public static int Pending => 0;
        public static void Patch() { }
        public static void TellIfStillSilent(MPAPI.Interfaces.IServer? s, MPAPI.Interfaces.IPlayer p, HashSet<byte> h) { }
    }
}
