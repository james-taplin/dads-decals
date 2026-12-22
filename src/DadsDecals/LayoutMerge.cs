using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;

namespace DadsDecals
{
    /// <summary>
    /// Three-way merging of a car's layout, so players can work on the same car at the same time.
    /// Plain data in, plain data out: no Unity or Multiplayer types.
    /// </summary>
    public static class LayoutMerge
    {
        /// <summary>A decal's content for comparing. Who placed it doesn't count as a change.</summary>
        public static string Key(DecalPlacement d)
        {
            if (d.PlacedBy.Length > 0)
            {
                d = d.Clone();
                d.PlacedBy = "";
            }
            return JsonConvert.SerializeObject(d);
        }

        private static string Key(IEnumerable<DecalPlacement> decals) => string.Join("\n", decals.Select(Key));

        /// <summary>The paint-link settings: compared and merged as one unit.</summary>
        private static string PaintKey(LocoLayout l) =>
            $"{l.LinkToPaint}|{l.CurrentTheme}|" +
            string.Join("|", l.ByTheme.OrderBy(kv => kv.Key, System.StringComparer.Ordinal).Select(kv => kv.Key + ":" + Key(kv.Value)));

        /// <summary>Same decals, order and paint settings? (Ignores the car's name and who placed what.)</summary>
        public static bool Same(LocoLayout a, LocoLayout b) => Key(a.Decals) == Key(b.Decals) && PaintKey(a) == PaintKey(b);

        private static Dictionary<string, DecalPlacement> Index(LocoLayout? l) =>
            l == null ? new Dictionary<string, DecalPlacement>() : l.Decals.GroupBy(d => d.Id).ToDictionary(g => g.Key, g => g.First());

        /// <summary>
        /// <paramref name="remote"/> with our own changes since <paramref name="agreed"/> replayed on top.
        /// Decals only one side touched keep that side's version; if both changed the same decal, ours
        /// wins; if the other side deleted a decal, it stays deleted.
        /// </summary>
        /// <param name="agreed">The last layout both sides had.</param>
        /// <param name="sent">What we last sent and haven't had an answer to, if anything.</param>
        public static LocoLayout ThreeWay(LocoLayout? agreed, LocoLayout? sent, LocoLayout local, LocoLayout remote)
        {
            var b = Index(agreed);
            var s = Index(sent);
            var l = Index(local);
            var r = Index(remote);

            var localOrder = local.Decals.Select(d => d.Id).Where(b.ContainsKey);
            var agreedOrder = (agreed?.Decals ?? new List<DecalPlacement>()).Select(d => d.Id).Where(l.ContainsKey);
            var restacked = !localOrder.SequenceEqual(agreedOrder);
            var order = restacked ? l.Keys.Concat(r.Keys) : r.Keys.Concat(l.Keys);

            var merged = new List<DecalPlacement>();
            foreach (var id in order.Distinct())
            {
                var inLocal = l.TryGetValue(id, out var mine);
                var inRemote = r.TryGetValue(id, out var theirs);
                var known = b.TryGetValue(id, out var was);
                if (inLocal && inRemote)
                {
                    if (known && Key(mine!) == Key(was!)) merged.Add(theirs!);
                    else
                    {
                        var d = mine!.Clone();
                        d.PlacedBy = theirs!.PlacedBy;
                        merged.Add(d);
                    }
                }
                else if (inLocal)
                {
                    if (!known) merged.Add(mine!);                       // ours, and new to them
                }
                else if (!known && !s.ContainsKey(id)) merged.Add(theirs!);   // theirs, and new to us
            }

            var paint = agreed != null && PaintKey(local) != PaintKey(agreed) ? local
                      : agreed == null && PaintKey(local) != PaintKey(new LocoLayout()) ? local
                      : remote;
            return new LocoLayout
            {
                CarGuid = remote.CarGuid,
                CarId = remote.CarId,
                LiveryId = remote.LiveryId,
                Decals = merged,
                LinkToPaint = paint.LinkToPaint,
                CurrentTheme = paint.CurrentTheme,
                ByTheme = paint.ByTheme,
            };
        }

        private static readonly JsonSerializerSettings Replace = new JsonSerializerSettings { ObjectCreationHandling = ObjectCreationHandling.Replace };

        /// <summary>
        /// Updates <paramref name="target"/> to match <paramref name="src"/>, reusing decal objects
        /// with the same Id so a selected (or dragged) decal stays selected.
        /// </summary>
        public static void Into(LocoLayout target, LocoLayout src)
        {
            if (src.CarId.Length > 0) target.CarId = src.CarId;
            if (src.LiveryId.Length > 0) target.LiveryId = src.LiveryId;
            target.LinkToPaint = src.LinkToPaint;
            target.CurrentTheme = src.CurrentTheme;
            target.ByTheme = src.ByTheme;
            var existing = Index(target);
            var merged = new List<DecalPlacement>(src.Decals.Count);
            foreach (var d in src.Decals)
            {
                if (existing.TryGetValue(d.Id, out var t))
                {
                    JsonConvert.PopulateObject(JsonConvert.SerializeObject(d), t, Replace);
                    merged.Add(t);
                    existing.Remove(d.Id);
                }
                else merged.Add(d);
            }
            target.Decals = merged;
        }

        /// <summary>
        /// Brings an undo snapshot up to date with what other players did between
        /// <paramref name="before"/> and <paramref name="after"/>, so our undo only undoes our own work.
        /// </summary>
        public static void Rebase(List<DecalPlacement> snapshot, List<DecalPlacement> before, List<DecalPlacement> after)
        {
            var old = before.GroupBy(d => d.Id).ToDictionary(g => g.Key, g => g.First());
            var now = after.GroupBy(d => d.Id).ToDictionary(g => g.Key, g => g.First());
            snapshot.RemoveAll(d => old.ContainsKey(d.Id) && !now.ContainsKey(d.Id));
            foreach (var d in after)
            {
                var i = snapshot.FindIndex(x => x.Id == d.Id);
                if (!old.TryGetValue(d.Id, out var was))
                {
                    if (i < 0) snapshot.Add(d.Clone());
                }
                else if (i >= 0 && Key(was) != Key(d)) snapshot[i] = d.Clone();
            }
        }
    }
}
