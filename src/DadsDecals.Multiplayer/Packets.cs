using System.Collections.Generic;
using System.IO;
using MPAPI.Interfaces.Packets;

namespace DadsDecals.Multiplayer
{
    // Hand-written serialisation keeps the wire format explicit; bump Sync.Protocol when it changes.
    // Protocol 2 (0.5.1-beta): guest edits, permissions, picture transfer.
    // Protocol 3 (1.0.0): edit numbers, "outdated" answers, picture hashes inside the layout.
    // Hello, and Welcome up to HostVersion, must never change: they're how versions find out they differ.

    /// <summary>Guest → host, once the guest's world has loaded: "I have Dad's Decals".</summary>
    public sealed class HelloPacket : ISerializablePacket
    {
        public int Protocol;
        public string Version = "";

        public void Serialize(BinaryWriter w) { w.Write(Protocol); w.Write(Version); }
        public void Deserialize(BinaryReader r) { Protocol = r.ReadInt32(); Version = r.ReadString(); }
    }

    /// <summary>Host → guest, the reply to Hello: versions and what the guest may do. Layouts follow if the protocols match.</summary>
    public sealed class WelcomePacket : ISerializablePacket
    {
        public int Protocol;
        public string HostVersion = "";
        public bool GuestsCanEdit;
        public bool Blocked;

        public void Serialize(BinaryWriter w) { w.Write(Protocol); w.Write(HostVersion); w.Write(GuestsCanEdit); w.Write(Blocked); }
        public void Deserialize(BinaryReader r) { Protocol = r.ReadInt32(); HostVersion = r.ReadString(); if (Protocol != Sync.Protocol) return; GuestsCanEdit = r.ReadBoolean(); Blocked = r.ReadBoolean(); }
    }

    /// <summary>Host → guest: the host changed "guests can edit" or this guest's blocked state.</summary>
    public sealed class PermissionsPacket : ISerializablePacket
    {
        public bool GuestsCanEdit;
        public bool Blocked;

        public void Serialize(BinaryWriter w) { w.Write(GuestsCanEdit); w.Write(Blocked); }
        public void Deserialize(BinaryReader r) { GuestsCanEdit = r.ReadBoolean(); Blocked = r.ReadBoolean(); }
    }

    /// <summary>A car's whole layout (JSON, wire form: see Sync) and its version.</summary>
    public abstract class LayoutPacketBase : ISerializablePacket
    {
        public string CarGuid = "";
        public int Version;
        public string Json = "";

        public virtual void Serialize(BinaryWriter w) { w.Write(CarGuid); w.Write(Version); w.Write(Json); }
        public virtual void Deserialize(BinaryReader r) { CarGuid = r.ReadString(); Version = r.ReadInt32(); Json = r.ReadString(); }
    }

    /// <summary>Host → guest(s): the current layout of one car.</summary>
    public sealed class CarLayoutPacket : LayoutPacketBase { }

    /// <summary>Guest → host: "here's my edit of this car, made on top of version <see cref="LayoutPacketBase.Version"/>".</summary>
    public sealed class CarLayoutEditPacket : LayoutPacketBase
    {
        public int Number;

        public override void Serialize(BinaryWriter w) { base.Serialize(w); w.Write(Number); }
        public override void Deserialize(BinaryReader r) { base.Deserialize(r); Number = r.ReadInt32(); }
    }

    /// <summary>
    /// Host → guest: the edit wasn't taken; here's what the host has. With a Reason it was refused, so
    /// go back to that. Without one it was only outdated: merge and send again.
    /// </summary>
    public sealed class EditRejectedPacket : LayoutPacketBase
    {
        public int Number;
        public string Reason = "";

        public override void Serialize(BinaryWriter w) { base.Serialize(w); w.Write(Number); w.Write(Reason); }
        public override void Deserialize(BinaryReader r) { base.Deserialize(r); Number = r.ReadInt32(); Reason = r.ReadString(); }
    }

    /// <summary>Either way: "please send me these pictures" (SHA-1s).</summary>
    public sealed class ImageRequestPacket : ISerializablePacket
    {
        public List<string> Hashes = new List<string>();

        public void Serialize(BinaryWriter w) { w.Write(Hashes.Count); foreach (var h in Hashes) w.Write(h); }

        public void Deserialize(BinaryReader r)
        {
            var n = r.ReadInt32();
            if (n < 0 || n > 4096) throw new InvalidDataException("too many pictures");
            Hashes = new List<string>(n);
            for (var i = 0; i < n; i++) Hashes.Add(r.ReadString());
        }
    }

    /// <summary>Either way: one piece of a picture (≤ 32 KB).</summary>
    public sealed class ImageChunkPacket : ISerializablePacket
    {
        public const int ChunkSize = 32 * 1024;

        public string Hash = "";
        public int Index;
        public int Count;
        public byte[] Bytes = new byte[0];

        public void Serialize(BinaryWriter w) { w.Write(Hash); w.Write(Index); w.Write(Count); w.Write(Bytes.Length); w.Write(Bytes); }

        public void Deserialize(BinaryReader r)
        {
            Hash = r.ReadString();
            Index = r.ReadInt32();
            Count = r.ReadInt32();
            var len = r.ReadInt32();
            if (len < 0 || len > ChunkSize) throw new InvalidDataException("chunk too big");
            Bytes = r.ReadBytes(len);
        }
    }
}
