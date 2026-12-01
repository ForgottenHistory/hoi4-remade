using System.Collections.Generic;
using UnityEngine;

namespace Hoi4.Units
{
    /// <summary>
    /// Presentation: front lines along the same border are drawn side by side, like HOI4, instead of on top of
    /// each other (prototype: Tools/prototypes/battleplan/stack.py, checked against an HOI4 screenshot of three
    /// armies on the Silesian border). Per point of a line, its slot is the number of the owner's lines ranked
    /// before it (army, then plan id) that run along the same stretch there; the slots are eased along the line
    /// (where another army's line starts or ends the line slides over rather than jumping), and each point moves
    /// that many line widths towards our side. Army 1 stays on the border. Only the drawing, the labels and the
    /// hover use the stacked lines (Drawn); the simulation and the offensives' arrows keep the traced border.
    /// </summary>
    public sealed partial class Hoi4BattlePlans
    {
        [Tooltip("Stacked front lines: distance between two lines along the same border, in line widths")]
        public float stackStep = 1.0f;
        [Tooltip("Stacked front lines: how far along the line a change of slot eases over (map px each way)")]
        public float stackEasePx = 3f;

        /// <summary>Every drawn front line's Drawn chains (and labels) from its traced Chains and the lines beside it.</summary>
        void StackLines()
        {
            var lines = new List<Hoi4BattlePlan>();
            foreach (var p in plans)
                if (IsDrawn(p) && p.IsFront && p.Chains != null) lines.Add(p);
            lines.Sort((a, b) => a.Owner != b.Owner ? a.Owner.CompareTo(b.Owner) : a.ArmyId != b.ArmyId ? a.ArmyId.CompareTo(b.ArmyId) : a.Id.CompareTo(b.Id));
            float width = lineWidthPx * worldPerPxX;
            float tol = width * 0.6f;          // two traced lines this close follow the same border
            float cell = tol;
            float step = width * stackStep;
            float ease = stackEasePx * worldPerPxX;

            // each line's traced points in a grid, to ask "does line k run here?"
            var grids = new List<Dictionary<(int, int), List<Vector2>>>();
            foreach (var p in lines)
            {
                var g = new Dictionary<(int, int), List<Vector2>>();
                foreach (var chain in p.Chains)
                    foreach (var v in chain)
                    {
                        var k = ((int)Mathf.Floor(v.x / cell), (int)Mathf.Floor(v.z / cell));
                        if (!g.TryGetValue(k, out var l)) g[k] = l = new List<Vector2>();
                        l.Add(new Vector2(v.x, v.z));
                    }
                grids.Add(g);
            }
            bool Near(Dictionary<(int, int), List<Vector2>> g, Vector2 q)
            {
                int cx = (int)Mathf.Floor(q.x / cell), cz = (int)Mathf.Floor(q.y / cell);
                for (int dx = -1; dx <= 1; dx++)
                    for (int dz = -1; dz <= 1; dz++)
                        if (g.TryGetValue((cx + dx, cz + dz), out var l))
                            foreach (var v in l) if ((v - q).sqrMagnitude <= tol * tol) return true;
                return false;
            }

            for (int i = 0; i < lines.Count; i++)
            {
                var p = lines[i];
                bool stacked = false;
                var drawn = new List<List<Vector3>>(p.Chains.Count);
                foreach (var chain in p.Chains)
                {
                    int n = chain.Count;
                    var slots = new float[n];
                    bool any = false;
                    for (int k = 0; k < n; k++)
                    {
                        var q = new Vector2(chain[k].x, chain[k].z);
                        int s = 0;
                        for (int j = 0; j < i; j++)
                            if (lines[j].Owner == p.Owner && Near(grids[j], q)) s++;
                        slots[k] = s;
                        any |= s > 0;
                    }
                    if (!any || n < 2) { drawn.Add(chain); continue; }
                    stacked = true;
                    drawn.Add(Offset(chain, Ease(chain, slots, ease), step));
                }
                p.Drawn = stacked ? drawn : null;
                if (stacked || p.LabelsStacked) { p.LabelsStacked = stacked; ComputeLabelAnchor(p); }
            }
        }

        /// <summary>The slots averaged over +-ease of length along the chain.</summary>
        static float[] Ease(List<Vector3> chain, float[] slots, float ease)
        {
            int n = chain.Count;
            var at = new float[n];
            for (int k = 1; k < n; k++) at[k] = at[k - 1] + Vector3.Distance(chain[k - 1], chain[k]);
            var eased = new float[n];
            int lo = 0, hi = 0;
            float sum = 0f;
            for (int k = 0; k < n; k++)
            {
                while (hi < n && at[hi] <= at[k] + ease) sum += slots[hi++];
                while (at[lo] < at[k] - ease) sum -= slots[lo++];
                eased[k] = sum / (hi - lo);
            }
            return eased;
        }

        /// <summary>Each point moved towards our side (right of travel: the enemy is on the left) by slot x step,
        /// then smoothed a little (a corner's offset points crowd on its inside).</summary>
        static List<Vector3> Offset(List<Vector3> chain, float[] slots, float step)
        {
            int n = chain.Count;
            var res = new List<Vector3>(n);
            for (int k = 0; k < n; k++)
            {
                var t = chain[Mathf.Min(k + 1, n - 1)] - chain[Mathf.Max(k - 1, 0)];
                t.y = 0f;
                t = t.sqrMagnitude > 1e-14f ? t.normalized : Vector3.right;
                var left = new Vector3(-t.z, 0f, t.x);          // as AddRibbon: the enemy side
                res.Add(chain[k] - left * (slots[k] * step));
            }
            var tmp = new Vector3[n];
            for (int pass = 0; pass < 4 && n > 2; pass++)
            {
                tmp[0] = res[0];
                tmp[n - 1] = res[n - 1];
                for (int k = 1; k < n - 1; k++) tmp[k] = (res[k - 1] + res[k] * 2f + res[k + 1]) * 0.25f;
                for (int k = 0; k < n; k++) res[k] = tmp[k];
            }
            return res;
        }
    }
}
