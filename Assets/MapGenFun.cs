// Reverse / Reveal — "Fun" Research-Driven Map Generator for Unity 3D (Pure C# MonoBehaviour)
// Drop directly into Assets/Scripts/MapGenFun.cs and drag onto an empty GameObject.
// Works in Unity 2020–6 (Built-in RP, URP, HDRP, Desktop, Mobile, WebGL).
// Zero external dependencies, zero UnityEngine.Random/Mathf transcendental calls:
// matches mapgen_fun.cpp's exact deterministic 64-bit FNV-1a MapHash on every platform.
//
// Static API also remains available:
//   var p = new MapGenFun.Params { Seed = 4219, Width = 120, Height = 40, Bands = 6 };
//   if (MapGenFun.GenerateBest(p, out var level, out var lastFail)) {
//       string hash = level.MapHashHex;
//       Vector3 spawnPos = level.ToUnityWorld(level.Spawn, tileSize: 2f);
//       string json = level.ToJson(); // matches mapgen_fun.cpp --json
//   }

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
#if UNITY_5_3_OR_NEWER
using UnityEngine;
#endif

namespace ReverseReveal.MapGen
{
#if UNITY_5_3_OR_NEWER
    public sealed class MapGenFun : MonoBehaviour
#else
    public sealed class MapGenFun
#endif
    {
        public const byte Solid = 0;
        public const byte Air = 1;

        public enum Tier { F = 0, T1 = 1, T2 = 2, T3 = 3 }
        public enum ShortcutType { WallClear = 0, OneWayDoor = 1, RafterJumpPad = 2, Teleporter = 3 }
        public enum LandmarkKind { Rotunda = 0, PillarHub = 1, TwinGallery = 2 }

        public struct PointD
        {
            public double X, Y;
            public PointD(double x, double y) { X = x; Y = y; }
        }

        public struct Cell
        {
            public int X, Y;
            public Cell(int x, int y) { X = x; Y = y; }
        }

        public struct Bounds
        {
            public int X0, Y0, X1, Y1;
            public Bounds(int x0, int y0, int x1, int y1) { X0 = x0; Y0 = y0; X1 = x1; Y1 = y1; }
        }

        public sealed class Params
        {
            public int Width = 120;
            public int Height = 40;
            public int Bands = 6;
            public int Corridor = 3;
            public int PathsMin = 2;
            public int PathsMax = 3;
            public int ControlPoints = 3;
            public double Sharpness = 1.0;
            public double Order = 0.5;
            public double BreakChancePct = 3.0;
            public int Branches = 4;
            public double LoopBias = 0.35;
            public int Need = -1;
            public int T1 = -1;
            public int T2 = -1;
            public int T3 = -1;
            public int F = -1;
            public int Tries = 60;
            public int Pool = 4;
            public ulong Seed = 4219UL;
        }

        public sealed class Landmark
        {
            public LandmarkKind Kind;
            public int Band;
            public Cell Center;
            public int Rx, Ry;
        }

        public sealed class Socket
        {
            public int Id;
            public Tier Tier;
            public Cell Cell;
            public int Band;
            public bool Required;
            public int Detour;
            public int Edge = -1;
        }

        public sealed class ShortcutEdge
        {
            public int Id;
            public ShortcutType Type;
            public Cell A, B;
            public bool Forward;
            public int Cost, Dx, Dy;
            public List<Cell> Center = new List<Cell>();
            public List<Cell> Affected = new List<Cell>();
            public List<Cell> Flight = new List<Cell>();
            public int Saving;
            public int ChainGain;
            public int Socket = -1;
            public int BandDist;
        }

        public sealed class FunMetrics
        {
            public int Overall, Compression, Synergy, Locality, RiskReward, TortuosityScore, LandmarkScore;
            public double Tortuosity, AvgBandDist, PositiveEvRatio, ChainSynergy;
            public int OverlapPct;
        }

        public sealed class ValidationCheck
        {
            public bool Pass;
            public string Label;
            public ValidationCheck(bool pass, string label) { Pass = pass; Label = label; }
        }

        public sealed class Report
        {
            public bool Ok;
            public List<ValidationCheck> Checks = new List<ValidationCheck>();
            public int InboundBase = -1, InboundF = -1, ReturnBase = -1, ReturnReq = -1, ReturnAll = -1;
            public int ReachableSockets, ReachableRequired, RequiredCount, DijkstraRuns;
        }

        public sealed class Level
        {
            public int Width, Height, RoomR, Bands, Corridor = 3, Need;
            public ulong Seed;
            public Bounds Bounds;
            public int[] BandEdges = Array.Empty<int>();
            public byte[] Cells = Array.Empty<byte>();
            public Cell Spawn, Goal;
            public int[] DistFromSpawn = Array.Empty<int>();
            public int[] DistFromGoal = Array.Empty<int>();
            public int BaseLength = -1;
            public List<Landmark> Landmarks = new List<Landmark>();
            public List<Socket> Sockets = new List<Socket>();
            public List<ShortcutEdge> Edges = new List<ShortcutEdge>();
            public Report Report = new Report();
            public FunMetrics Fun = new FunMetrics();
            public ulong MapHash;
            public string MapHashHex => MapHash.ToString("x16", CultureInfo.InvariantCulture);
            public string FailReason = "";

            public int Idx(int x, int y) => y * Width + x;
            public int Idx(Cell c) => c.Y * Width + c.X;
            public bool InBounds(int x, int y) => x >= 0 && y >= 0 && x < Width && y < Height;
            public bool IsAir(int x, int y) => InBounds(x, y) && Cells[Idx(x, y)] == Air;

            public int BandOf(int x)
            {
                for (int k = 0; k < Bands; k++)
                    if (x < BandEdges[k + 1]) return k;
                return Bands - 1;
            }

#if UNITY_5_3_OR_NEWER
            /// <summary>Maps 2D grid (x,y) to Unity 3D Y-up world coordinates matching the top-down Canvas orientation.</summary>
            public Vector3 ToUnityWorld(int x, int y, float tileSize = 1f, float elevation = 0f)
                => new Vector3(x * tileSize, elevation, (Height - 1 - y) * tileSize);

            public Vector3 ToUnityWorld(Cell c, float tileSize = 1f, float elevation = 0f)
                => ToUnityWorld(c.X, c.Y, tileSize, elevation);
#else
            /// <summary>Maps 2D grid (x,y) to Unity 3D Y-up world coordinates matching the top-down Canvas orientation.</summary>
            public (float X, float Y, float Z) ToUnityWorld(int x, int y, float tileSize = 1f, float elevation = 0f)
                => (x * tileSize, elevation, (Height - 1 - y) * tileSize);

            public (float X, float Y, float Z) ToUnityWorld(Cell c, float tileSize = 1f, float elevation = 0f)
                => ToUnityWorld(c.X, c.Y, tileSize, elevation);
#endif

            /// <summary>Exports this level as JSON matching mapgen_fun.cpp --json.</summary>
            public string ToJson()
            {
                var sb = new StringBuilder(Width * Height + 4096);
                void WriteCells(List<Cell> list)
                {
                    sb.Append('[');
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        sb.Append("{\"x\":").Append(list[i].X).Append(",\"y\":").Append(list[i].Y).Append('}');
                    }
                    sb.Append(']');
                }

                sb.Append("{\n");
                sb.Append("  \"seed\": ").Append(Seed).Append(",\n");
                sb.Append("  \"mapHash\": \"").Append(MapHashHex).Append("\",\n");
                sb.Append("  \"width\": ").Append(Width).Append(",\n");
                sb.Append("  \"height\": ").Append(Height).Append(",\n");
                sb.Append("  \"bands\": ").Append(Bands).Append(",\n");
                sb.Append("  \"corridor\": ").Append(Corridor).Append(",\n");
                sb.Append("  \"roomR\": ").Append(RoomR).Append(",\n");
                sb.Append("  \"baseLength\": ").Append(BaseLength).Append(",\n");
                sb.Append("  \"need\": ").Append(Need).Append(",\n");
                sb.Append("  \"spawn\": {\"x\":").Append(Spawn.X).Append(",\"y\":").Append(Spawn.Y).Append("},\n");
                sb.Append("  \"goal\": {\"x\":").Append(Goal.X).Append(",\"y\":").Append(Goal.Y).Append("},\n");
                sb.Append("  \"bounds\": {\"x0\":").Append(Bounds.X0).Append(",\"y0\":").Append(Bounds.Y0)
                  .Append(",\"x1\":").Append(Bounds.X1).Append(",\"y1\":").Append(Bounds.Y1).Append("},\n");
                sb.Append("  \"bandEdges\": [").Append(string.Join(",", BandEdges)).Append("],\n");

                sb.Append("  \"landmarks\": [");
                for (int i = 0; i < Landmarks.Count; i++)
                {
                    var lm = Landmarks[i];
                    if (i > 0) sb.Append(',');
                    sb.Append("{\"kind\":\"").Append(LandmarkName(lm.Kind)).Append("\",\"band\":").Append(lm.Band)
                      .Append(",\"x\":").Append(lm.Center.X).Append(",\"y\":").Append(lm.Center.Y)
                      .Append(",\"rx\":").Append(lm.Rx).Append(",\"ry\":").Append(lm.Ry).Append('}');
                }
                sb.Append("],\n");

                sb.Append("  \"sockets\": [");
                for (int i = 0; i < Sockets.Count; i++)
                {
                    var s = Sockets[i];
                    if (i > 0) sb.Append(',');
                    sb.Append("{\"id\":").Append(s.Id).Append(",\"tier\":\"").Append(TierName(s.Tier))
                      .Append("\",\"band\":").Append(s.Band).Append(",\"required\":").Append(s.Required ? "true" : "false")
                      .Append(",\"x\":").Append(s.Cell.X).Append(",\"y\":").Append(s.Cell.Y)
                      .Append(",\"detour\":").Append(s.Detour).Append(",\"edge\":").Append(s.Edge).Append('}');
                }
                sb.Append("],\n");

                sb.Append("  \"edges\": [");
                for (int i = 0; i < Edges.Count; i++)
                {
                    var e = Edges[i];
                    if (i > 0) sb.Append(',');
                    sb.Append("{\"id\":").Append(e.Id).Append(",\"type\":\"").Append(TypeName(e.Type))
                      .Append("\",\"socket\":").Append(e.Socket).Append(",\"forward\":").Append(e.Forward ? "true" : "false")
                      .Append(",\"cost\":").Append(e.Cost).Append(",\"dx\":").Append(e.Dx).Append(",\"dy\":").Append(e.Dy)
                      .Append(",\"saving\":").Append(e.Saving).Append(",\"chainGain\":").Append(e.ChainGain)
                      .Append(",\"bandDist\":").Append(e.BandDist)
                      .Append(",\"a\":{\"x\":").Append(e.A.X).Append(",\"y\":").Append(e.A.Y).Append('}')
                      .Append(",\"b\":{\"x\":").Append(e.B.X).Append(",\"y\":").Append(e.B.Y).Append('}')
                      .Append(",\"affected\":");
                    WriteCells(e.Affected);
                    sb.Append(",\"flight\":");
                    WriteCells(e.Flight);
                    sb.Append('}');
                }
                sb.Append("],\n");

                sb.Append("  \"report\": {\"ok\":").Append(Report.Ok ? "true" : "false")
                  .Append(",\"inboundBase\":").Append(Report.InboundBase)
                  .Append(",\"inboundF\":").Append(Report.InboundF)
                  .Append(",\"returnBase\":").Append(Report.ReturnBase)
                  .Append(",\"returnReq\":").Append(Report.ReturnReq)
                  .Append(",\"returnAll\":").Append(Report.ReturnAll)
                  .Append(",\"overlapPct\":").Append(Fun.OverlapPct).Append("},\n");

                sb.Append("  \"fun\": {\"overall\":").Append(Fun.Overall)
                  .Append(",\"compression\":").Append(Fun.Compression)
                  .Append(",\"synergy\":").Append(Fun.Synergy)
                  .Append(",\"locality\":").Append(Fun.Locality)
                  .Append(",\"riskReward\":").Append(Fun.RiskReward)
                  .Append(",\"tortuosityScore\":").Append(Fun.TortuosityScore)
                  .Append(",\"landmarkScore\":").Append(Fun.LandmarkScore)
                  .Append(",\"tortuosity\":").Append(Fun.Tortuosity.ToString("F4", CultureInfo.InvariantCulture))
                  .Append("},\n");

                sb.Append("  \"cells\": \"");
                for (int i = 0; i < Cells.Length; i++) sb.Append(Cells[i] == Air ? '1' : '0');
                sb.Append("\"\n}\n");
                return sb.ToString();
            }
        }

        // ==================== Deterministic RNG (xoshiro256** + SplitMix64) ====================

        private struct FastRng
        {
            private ulong _s0, _s1, _s2, _s3;
            private const double InvPow53 = 1.0 / 9007199254740992.0; // exact 2^-53

            public static ulong Mix64(ulong z)
            {
                unchecked
                {
                    z = (z ^ (z >> 30)) * 0xbf58476d1ce4e5b9UL;
                    z = (z ^ (z >> 27)) * 0x94d049bb133111ebUL;
                    return z ^ (z >> 31);
                }
            }

            public FastRng(ulong seed)
            {
                unchecked
                {
                    seed += 0x9e3779b97f4a7c15UL; _s0 = Mix64(seed);
                    seed += 0x9e3779b97f4a7c15UL; _s1 = Mix64(seed);
                    seed += 0x9e3779b97f4a7c15UL; _s2 = Mix64(seed);
                    seed += 0x9e3779b97f4a7c15UL; _s3 = Mix64(seed);
                }
            }

            private static ulong Rotl(ulong x, int k) => (x << k) | (x >> (64 - k));

            public ulong NextU64()
            {
                unchecked
                {
                    ulong result = Rotl(_s1 * 5UL, 7) * 9UL;
                    ulong t = _s1 << 17;
                    _s2 ^= _s0; _s3 ^= _s1; _s1 ^= _s2; _s0 ^= _s3;
                    _s2 ^= t;
                    _s3 = Rotl(_s3, 45);
                    return result;
                }
            }

            public double NextDouble() => (NextU64() >> 11) * InvPow53;
            public int NextInt(int n) => n <= 1 ? 0 : (int)(NextDouble() * n);
            public int Range(int lo, int hi) => hi <= lo ? lo : lo + NextInt(hi - lo + 1);
            public double RangeD(double lo, double hi) => lo + (hi - lo) * NextDouble();
        }

        private static ulong MixSeed(ulong seed, int attempt)
        {
            unchecked { return FastRng.Mix64(seed + 0x9e3779b97f4a7c15UL * (ulong)(attempt + 1)); }
        }

        private static int ClampI(int v, int lo, int hi) => v < lo ? lo : (v > hi ? hi : v);
        private static double ClampD(double v, double lo, double hi) => v < lo ? lo : (v > hi ? hi : v);
        private static int LlRound(double x) => (int)Math.Round(x, MidpointRounding.AwayFromZero);

        private static void Shuffle<T>(List<T> list, ref FastRng rng)
        {
            for (int i = list.Count - 1; i > 0; i--)
            {
                int j = rng.NextInt(i + 1);
                T tmp = list[i]; list[i] = list[j]; list[j] = tmp;
            }
        }

        public static string TierName(Tier t) => t == Tier.F ? "F" : t == Tier.T1 ? "1" : t == Tier.T2 ? "2" : "3";
        public static string TypeName(ShortcutType t)
        {
            switch (t)
            {
                case ShortcutType.WallClear: return "WALL_CLEAR";
                case ShortcutType.OneWayDoor: return "ONE_WAY_DOOR";
                case ShortcutType.RafterJumpPad: return "RAFTER_JUMP_PAD";
                default: return "TELEPORTER";
            }
        }
        public static string LandmarkName(LandmarkKind k)
        {
            switch (k)
            {
                case LandmarkKind.Rotunda: return "ROTUNDA";
                case LandmarkKind.PillarHub: return "PILLAR_HUB";
                default: return "TWIN_GALLERY";
            }
        }

        // ==================== Geometry & Curve Carving ====================

        private static void AppendLine(int x0, int y0, int x1, int y1, List<Cell> output)
        {
            int dx = Math.Abs(x1 - x0), dy = -Math.Abs(y1 - y0);
            int sx = x0 < x1 ? 1 : -1, sy = y0 < y1 ? 1 : -1;
            int err = dx + dy;
            while (x0 != x1 || y0 != y1)
            {
                int e2 = err * 2;
                if (e2 - dy > dx - e2) { err += dy; x0 += sx; }
                else { err += dx; y0 += sy; }
                output.Add(new Cell(x0, y0));
            }
        }

        private static void CarvePath(byte[] grid, int W, int H, List<Cell> cl, int w,
                                      double qPct, ref FastRng rng, byte[] scratch, List<int> touched)
        {
            if (cl.Count == 0) return;
            int lo = -((w - 1) / 2), hi = w / 2;
            double q = qPct / 100.0;
            int minGap = Math.Max(3, w + 1);
            touched.Clear();

            bool prevValid = false;
            int px = 0, py = 0;
            int i = 0;
            while (i < cl.Count)
            {
                if (q > 0.0 && i > minGap && i + minGap < cl.Count && rng.NextDouble() < q)
                {
                    i += rng.Range(w, Math.Max(w, 2 * w));
                    prevValid = false;
                    continue;
                }
                int cx = cl[i].X, cy = cl[i].Y;
                void Stamp(int x, int y)
                {
                    if (x > 0 && x < W - 1 && y > 0 && y < H - 1)
                    {
                        int idx = y * W + x;
                        if (scratch[idx] == 0) { scratch[idx] = 1; touched.Add(idx); }
                    }
                }
                if (!prevValid || Math.Abs(cx - px) > 1 || Math.Abs(cy - py) > 1)
                {
                    for (int dy = lo; dy <= hi; dy++)
                        for (int dx = lo; dx <= hi; dx++) Stamp(cx + dx, cy + dy);
                }
                else
                {
                    int sx = cx - px, sy = cy - py;
                    if (sx != 0) { int ex = cx + (sx > 0 ? hi : lo); for (int dy = lo; dy <= hi; dy++) Stamp(ex, cy + dy); }
                    if (sy != 0) { int ey = cy + (sy > 0 ? hi : lo); for (int dx = lo; dx <= hi; dx++) Stamp(cx + dx, ey); }
                }
                px = cx; py = cy; prevValid = true;
                i++;
            }
            for (int k = 0; k < touched.Count; k++)
            {
                int idx = touched[k];
                grid[idx] = Air;
                scratch[idx] = 0;
            }
        }

        // ==================== Flat CSR Graph + Min-Heap Dijkstra ====================

        private sealed class ArcGraph
        {
            public readonly int[] Head;
            public readonly List<int> To = new List<int>();
            public readonly List<int> Cost = new List<int>();
            public readonly List<int> Next = new List<int>();

            public ArcGraph(int n)
            {
                Head = new int[n];
                for (int i = 0; i < n; i++) Head[i] = -1;
            }

            public void Add(int u, int v, int c)
            {
                To.Add(v); Cost.Add(c); Next.Add(Head[u]);
                Head[u] = To.Count - 1;
            }
        }

        private sealed class MinHeap
        {
            private int[] _d = new int[256];
            private int[] _u = new int[256];
            public int Count { get; private set; }

            public void Push(int dist, int node)
            {
                if (Count == _d.Length)
                {
                    Array.Resize(ref _d, _d.Length * 2);
                    Array.Resize(ref _u, _u.Length * 2);
                }
                int i = Count++;
                while (i > 0)
                {
                    int p = (i - 1) >> 1;
                    if (dist > _d[p] || (dist == _d[p] && node >= _u[p])) break;
                    _d[i] = _d[p]; _u[i] = _u[p]; i = p;
                }
                _d[i] = dist; _u[i] = node;
            }

            public void Pop(out int dist, out int node)
            {
                dist = _d[0]; node = _u[0];
                int last = --Count;
                if (last == 0) return;
                int ld = _d[last], lu = _u[last];
                int i = 0;
                while (true)
                {
                    int l = (i << 1) + 1;
                    if (l >= last) break;
                    int r = l + 1;
                    int c = (r < last && (_d[r] < _d[l] || (_d[r] == _d[l] && _u[r] < _u[l]))) ? r : l;
                    if (ld < _d[c] || (ld == _d[c] && lu <= _u[c])) break;
                    _d[i] = _d[c]; _u[i] = _u[c]; i = c;
                }
                _d[i] = ld; _u[i] = lu;
            }
        }

        private static readonly int[] Dx4 = { 1, -1, 0, 0 };
        private static readonly int[] Dy4 = { 0, 0, 1, -1 };

        private static int[] Bfs4(Level lv, Cell src)
        {
            int n = lv.Cells.Length;
            int[] dist = new int[n];
            for (int i = 0; i < n; i++) dist[i] = -1;
            int[] q = new int[n];
            int head = 0, tail = 0;
            int si = lv.Idx(src);
            dist[si] = 0;
            q[tail++] = si;
            while (head < tail)
            {
                int u = q[head++];
                int ux = u % lv.Width, uy = u / lv.Width;
                int nd = dist[u] + 1;
                for (int d = 0; d < 4; d++)
                {
                    int nx = ux + Dx4[d], ny = uy + Dy4[d];
                    if (!lv.IsAir(nx, ny)) continue;
                    int v = lv.Idx(nx, ny);
                    if (dist[v] >= 0) continue;
                    dist[v] = nd;
                    q[tail++] = v;
                }
            }
            return dist;
        }

        private static int Dijkstra(Level lv, Cell src, Cell dst, ArcGraph arcs, out int[] outDist, bool needFullField)
        {
            const int Inf = int.MaxValue / 4;
            int n = lv.Cells.Length;
            int[] dist = new int[n];
            for (int i = 0; i < n; i++) dist[i] = Inf;
            var pq = new MinHeap();
            int s = lv.Idx(src), g = lv.Idx(dst);
            dist[s] = 0;
            pq.Push(0, s);

            while (pq.Count > 0)
            {
                pq.Pop(out int d, out int u);
                if (d != dist[u]) continue;
                if (u == g && !needFullField) { outDist = null; return d; }
                int ux = u % lv.Width, uy = u / lv.Width;
                for (int dir = 0; dir < 4; dir++)
                {
                    int nx = ux + Dx4[dir], ny = uy + Dy4[dir];
                    if (!lv.IsAir(nx, ny)) continue;
                    int v = lv.Idx(nx, ny);
                    if (d + 1 < dist[v]) { dist[v] = d + 1; pq.Push(d + 1, v); }
                }
                for (int ai = arcs.Head[u]; ai >= 0; ai = arcs.Next[ai])
                {
                    int v = arcs.To[ai];
                    int nd = d + arcs.Cost[ai];
                    if (nd < dist[v]) { dist[v] = nd; pq.Push(nd, v); }
                }
            }
            outDist = needFullField ? dist : null;
            return dist[g];
        }

        private static List<int> RouteCells(Level lv, Cell src, Cell dst, ArcGraph arcs)
        {
            const int Inf = int.MaxValue / 4;
            int n = lv.Cells.Length;
            int[] dist = new int[n];
            int[] par = new int[n];
            for (int i = 0; i < n; i++) { dist[i] = Inf; par[i] = -1; }
            var pq = new MinHeap();
            int s = lv.Idx(src), g = lv.Idx(dst);
            dist[s] = 0;
            pq.Push(0, s);

            while (pq.Count > 0)
            {
                pq.Pop(out int d, out int u);
                if (d != dist[u]) continue;
                if (u == g) break;
                int ux = u % lv.Width, uy = u / lv.Width;
                for (int dir = 0; dir < 4; dir++)
                {
                    int nx = ux + Dx4[dir], ny = uy + Dy4[dir];
                    if (!lv.IsAir(nx, ny)) continue;
                    int v = lv.Idx(nx, ny);
                    if (d + 1 < dist[v]) { dist[v] = d + 1; par[v] = u; pq.Push(d + 1, v); }
                }
                for (int ai = arcs.Head[u]; ai >= 0; ai = arcs.Next[ai])
                {
                    int v = arcs.To[ai];
                    int nd = d + arcs.Cost[ai];
                    if (nd < dist[v]) { dist[v] = nd; par[v] = u; pq.Push(nd, v); }
                }
            }
            var output = new List<int>();
            if (dist[g] >= Inf) return output;
            for (int c = g; c >= 0; c = par[c]) output.Add(c);
            return output;
        }

        private static void AddEdgeArcs(Level lv, ShortcutEdge e, ArcGraph arcs)
        {
            int ia = lv.Idx(e.A), ib = lv.Idx(e.B);
            arcs.Add(ia, ib, e.Cost);
            if (e.Type == ShortcutType.WallClear) arcs.Add(ib, ia, e.Cost);
        }

        private static double RouteOverlap(Level lv)
        {
            var none = new ArcGraph(lv.Cells.Length);
            var retOnly = new ArcGraph(lv.Cells.Length);
            for (int i = 0; i < lv.Edges.Count; i++)
                if (!lv.Edges[i].Forward) AddEdgeArcs(lv, lv.Edges[i], retOnly);

            var inbound = RouteCells(lv, lv.Spawn, lv.Goal, none);
            var back = RouteCells(lv, lv.Goal, lv.Spawn, retOnly);
            if (back.Count == 0) return 0.0;
            byte[] onIn = new byte[lv.Cells.Length];
            for (int i = 0; i < inbound.Count; i++) onIn[inbound[i]] = 1;
            int shared = 0;
            for (int i = 0; i < back.Count; i++) shared += onIn[back[i]];
            return (double)shared / back.Count;
        }

        private static ulong ComputeMapHash(Level lv)
        {
            unchecked
            {
                ulong h = 1469598103934665603UL;
                void Mix(ulong v) { h ^= v; h *= 1099511628211UL; }
                Mix((ulong)lv.Width); Mix((ulong)lv.Height);
                for (int i = 0; i < lv.Cells.Length; i++) Mix(lv.Cells[i]);
                for (int i = 0; i < lv.Sockets.Count; i++)
                {
                    var s = lv.Sockets[i];
                    Mix((ulong)(int)s.Tier);
                    Mix((ulong)s.Cell.X); Mix((ulong)s.Cell.Y);
                    Mix(s.Required ? 1UL : 0UL);
                }
                for (int i = 0; i < lv.Edges.Count; i++)
                {
                    var e = lv.Edges[i];
                    Mix((ulong)(int)e.Type);
                    Mix((ulong)e.A.X); Mix((ulong)e.A.Y);
                    Mix((ulong)e.B.X); Mix((ulong)e.B.Y);
                }
                return h;
            }
        }

        // ==================== Landmark Carving ====================

        private static void CarveLandmark(Level lv, LandmarkKind kind, int band, Cell center)
        {
            int W = lv.Width, H = lv.Height;
            const int rx = 3, ry = 2;
            for (int y = Math.Max(1, center.Y - ry); y <= Math.Min(H - 2, center.Y + ry); y++)
            {
                for (int x = Math.Max(1, center.X - rx); x <= Math.Min(W - 2, center.X + rx); x++)
                {
                    if (kind == LandmarkKind.Rotunda)
                    {
                        double nx = (double)(x - center.X) / rx;
                        double ny = (double)(y - center.Y) / ry;
                        if (nx * nx + ny * ny > 1.25) continue;
                    }
                    lv.Cells[lv.Idx(x, y)] = Air;
                }
            }
            if (kind == LandmarkKind.PillarHub && center.X > 2 && center.X < W - 3 && center.Y > 2 && center.Y < H - 3)
                lv.Cells[lv.Idx(center.X, center.Y)] = Solid;
            else if (kind == LandmarkKind.TwinGallery && center.X > 3 && center.X < W - 4 && center.Y > 1 && center.Y < H - 2)
            {
                lv.Cells[lv.Idx(center.X - 1, center.Y)] = Solid;
                lv.Cells[lv.Idx(center.X + 1, center.Y)] = Solid;
            }
            lv.Landmarks.Add(new Landmark { Kind = kind, Band = band, Center = center, Rx = rx, Ry = ry });
        }

        // ==================== Core Fun Generator ====================

        private struct Tun
        {
            public Cell A, B;
            public int Run, Dx, Dy;
            public Tun(Cell a, Cell b, int run, int dx, int dy) { A = a; B = b; Run = run; Dx = dx; Dy = dy; }
        }

        private struct Cand
        {
            public Cell A, B;
            public int Saving, ChainGain, Run, Dx, Dy, BandDist;
            public double Score;
        }

        private static bool GenerateFunAttempt(Params P, ref FastRng rng, out Level outLv)
        {
            int W = P.Width, H = P.Height, K = P.Bands, w = P.Corridor;
            var lv = new Level { Width = W, Height = H, Bands = K, Corridor = w, Seed = P.Seed };
            outLv = lv;
            lv.RoomR = Math.Max(2, w);
            int pad = Math.Max(2, (w + 1) / 2);
            lv.Bounds = new Bounds(pad + lv.RoomR, pad + 1, W - 1 - pad - lv.RoomR, H - 2 - pad);
            if (lv.Bounds.X1 - lv.Bounds.X0 < K * 8 || lv.Bounds.Y1 - lv.Bounds.Y0 < 2 * w + 4)
            { lv.FailReason = "grid too small for these settings"; return false; }

            int N = W * H;
            lv.Cells = new byte[N];
            lv.BandEdges = new int[K + 1];
            for (int k = 0; k <= K; k++)
                lv.BandEdges[k] = lv.Bounds.X0 + LlRound((double)k * (lv.Bounds.X1 - lv.Bounds.X0) / K);
            double u = (double)(lv.Bounds.X1 - lv.Bounds.X0) / K;

            // ==================== Scrambled Neural-Cave Topology v2.1 ====================
            // 1) Build a layered feed-forward neural network DAG scaled to map size, Bands (K),
            //    and PathsMin..PathsMax (nodes per layer).
            // 2) Scramble hidden nodes according to Order (0 = wild full-arena scramble,
            //    1 = neat layered columns) with gentle spatial separation so crossings form bold
            //    rock islands instead of featureless blobs.
            // 3) Carve 2D Minecraft-style caves around exact straight-line edges using dual-frequency
            //    contrast-stretched fBm (macro chamber swells + craggy cavern walls) scaled strictly
            //    to Corridor (w) and Sharpness (roughness).
            // 4) Carve Branches organic side cheese caves/alcoves into empty rock space.
            // 5) Add organic boulder-fall cave-in gates scaled to Corridor so shortcuts stay juicy.

            uint seed32 = (uint)((P.Seed ^ (P.Seed >> 32)) & 0xFFFFFFFFUL);
            double Hash01(int ix, int iy, uint salt)
            {
                unchecked
                {
                    uint h = (uint)ix * 374761393u
                           + (uint)iy * 668265263u
                           + seed32 * 2246822519u
                           + salt * 3266489917u;
                    h = (h ^ (h >> 13)) * 1274126177u;
                    h = h ^ (h >> 16);
                    return h * (1.0 / 4294967296.0);
                }
            }
            double VNoise2(double x, double y, uint salt)
            {
                int ix = (int)Math.Floor(x);
                int iy = (int)Math.Floor(y);
                double fx = x - ix;
                double fy = y - iy;
                double ux = fx * fx * (3.0 - 2.0 * fx);
                double uy = fy * fy * (3.0 - 2.0 * fy);
                double a = Hash01(ix, iy, salt);
                double b = Hash01(ix + 1, iy, salt);
                double c = Hash01(ix, iy + 1, salt);
                double d = Hash01(ix + 1, iy + 1, salt);
                double ab = a + (b - a) * ux;
                double cd = c + (d - c) * ux;
                return ab + (cd - ab) * uy;
            }
            double Fbm2(double x, double y, uint salt)
            {
                double raw = VNoise2(x, y, salt) * 0.56
                           + VNoise2(x * 2.13 + 17.1, y * 2.13 + 31.7, salt + 1u) * 0.30
                           + VNoise2(x * 4.27 + 43.3, y * 4.27 + 11.9, salt + 2u) * 0.14;
                return ClampD((raw - 0.5) * 3.4, -1.0, 1.0);
            }

            int yMid = (lv.Bounds.Y0 + lv.Bounds.Y1) / 2;
            int ySpan = lv.Bounds.Y1 - lv.Bounds.Y0;
            int xSpan = lv.Bounds.X1 - lv.Bounds.X0;
            double loopBias = ClampD(P.LoopBias, 0.0, 1.0);
            double orderVal = ClampD(P.Order, 0.0, 1.0);
            double roughVal = ClampD(P.Sharpness, 0.0, 2.5);
            int pMin = ClampI(Math.Min(P.PathsMin, P.PathsMax), 2, 8);
            int pMax = ClampI(Math.Max(P.PathsMin, P.PathsMax), pMin, 10);

            // 1) Neural network DAG scaled to map size, K (Bands), and pMin..pMax (nodes/layer)
            int maxFitLayers = ClampI(xSpan / Math.Max(20, w * 6), 2, 5);
            int numHiddenLayers = ClampI(K - 2, 2, maxFitLayers);
            int maxPerLayerByHeight = ClampI(ySpan / Math.Max(10, w * 4), 2, 5);
            int maxTotalHidden = ClampI((int)(Math.Sqrt((double)xSpan * ySpan) / Math.Max(7.2, w * 2.05)), 5, 16);

            var layers = new List<List<int>> { new List<int> { 0 } };
            var nodeLayer = new List<int> { 0 };
            int nodeCount = 1;
            int hiddenLeft = maxTotalHidden;

            for (int l = 0; l < numHiddenLayers; l++)
            {
                int layersRem = numHiddenLayers - l;
                int minReserve = Math.Max(0, (layersRem - 1) * 2);
                int capNow = Math.Max(2, Math.Min(maxPerLayerByHeight, hiddenLeft - minReserve));
                int perLayer = ClampI(rng.Range(pMin, pMax), 2, capNow);
                var lids = new List<int>(perLayer);
                for (int j = 0; j < perLayer; j++)
                {
                    lids.Add(nodeCount++);
                    nodeLayer.Add(l + 1);
                }
                hiddenLeft -= perLayer;
                layers.Add(lids);
            }
            int goalId = nodeCount++;
            layers.Add(new List<int> { goalId });
            nodeLayer.Add(numHiddenLayers + 1);

            var nnEdges = new List<(int A, int B)>();
            bool HasNnEdge(int a, int b)
            {
                for (int i = 0; i < nnEdges.Count; i++)
                {
                    var e = nnEdges[i];
                    if ((e.A == a && e.B == b) || (e.A == b && e.B == a)) return true;
                }
                return false;
            }
            void AddNnEdge(int a, int b)
            {
                if (a != b && !HasNnEdge(a, b)) nnEdges.Add((a, b));
            }

            // Keep Spawn & Goal clearly splitting into 2 (or 3 on very open loopBias) routes
            int spawnDeg = Math.Min(layers[1].Count, (layers[1].Count >= 3 && loopBias >= 0.55 && w <= 4) ? 3 : 2);
            for (int i = 0; i < spawnDeg; i++) AddNnEdge(0, layers[1][i]);

            var lastHidden = layers[layers.Count - 2];
            int goalDeg = Math.Min(lastHidden.Count, (lastHidden.Count >= 3 && loopBias >= 0.55 && w <= 4) ? 3 : 2);
            for (int i = 0; i < goalDeg; i++) AddNnEdge(lastHidden[i], goalId);

            for (int li = 1; li + 2 < layers.Count; li++)
            {
                var cur = layers[li];
                var nxt = layers[li + 1];
                int[] inDeg = new int[nxt.Count];
                for (int ui = 0; ui < cur.Count; ui++)
                {
                    int primary = (ui + rng.NextInt(nxt.Count)) % nxt.Count;
                    AddNnEdge(cur[ui], nxt[primary]);
                    inDeg[primary]++;
                    if (nxt.Count >= 2 && rng.NextDouble() < 0.32 + loopBias * 0.58)
                    {
                        int sec = (primary + 1 + rng.NextInt(nxt.Count - 1)) % nxt.Count;
                        AddNnEdge(cur[ui], nxt[sec]);
                        inDeg[sec]++;
                    }
                }
                for (int vi = 0; vi < nxt.Count; vi++)
                {
                    if (inDeg[vi] == 0) AddNnEdge(cur[rng.NextInt(cur.Count)], nxt[vi]);
                }
            }
            for (int i = spawnDeg; i < layers[1].Count; i++)
            {
                int anchor = layers[1][i % spawnDeg];
                if (!HasNnEdge(anchor, layers[1][i]) && rng.NextDouble() < 0.65) AddNnEdge(anchor, layers[1][i]);
            }
            for (int i = goalDeg; i < lastHidden.Count; i++)
            {
                int anchor = lastHidden[i % goalDeg];
                if (!HasNnEdge(anchor, lastHidden[i]) && rng.NextDouble() < 0.65) AddNnEdge(anchor, lastHidden[i]);
            }

            // Skip-layer diagonal chords controlled by loopBias
            int skipTarget = Math.Max(1, LlRound(numHiddenLayers * (0.40 + loopBias * 1.35)));
            for (int sIdx = 0; sIdx < skipTarget && numHiddenLayers >= 3; sIdx++)
            {
                int lA = 1 + rng.NextInt(numHiddenLayers - 2);
                int lB = ClampI(lA + 2 + (loopBias > 0.6 && numHiddenLayers >= 4 && rng.NextDouble() < 0.35 ? 1 : 0), lA + 2, numHiddenLayers);
                int nu = layers[lA][rng.NextInt(layers[lA].Count)];
                int nv = layers[lB][rng.NextInt(layers[lB].Count)];
                AddNnEdge(nu, nv);
            }

            // 2) Anchor Spawn & Goal, then scramble hidden nodes with generous separation
            int anchorPadY = Math.Max(4, w + 2);
            int spawnJitter = Math.Max(1, ySpan / 6);
            int spawnY = ClampI(yMid + rng.Range(-spawnJitter, spawnJitter), lv.Bounds.Y0 + anchorPadY, lv.Bounds.Y1 - anchorPadY);
            int goalY = ClampI(yMid + rng.Range(-spawnJitter, spawnJitter), lv.Bounds.Y0 + anchorPadY, lv.Bounds.Y1 - anchorPadY);
            lv.Spawn = new Cell(lv.BandEdges[0], spawnY);
            lv.Goal = new Cell(lv.BandEdges[K], goalY);

            int minX = lv.Bounds.X0 + Math.Max(8, xSpan / 15);
            int maxX = lv.Bounds.X1 - Math.Max(8, xSpan / 15);
            int minY = lv.Bounds.Y0 + Math.Max(1, w / 2);
            int maxY = lv.Bounds.Y1 - Math.Max(1, w / 2);

            double baseMinNodeDist = ClampD(Math.Max(11.0, w * 4.2), 10.0, Math.Max(11.0, Math.Min(xSpan, ySpan) * 0.31));
            int minNodeDist2 = (int)(baseMinNodeDist * baseMinNodeDist);
            double baseMinAnchorDist = ClampD(Math.Max(12.0, w * 4.5), 11.0, Math.Max(12.0, Math.Min(xSpan, ySpan) * 0.36));
            int minAnchorDist2 = (int)(baseMinAnchorDist * baseMinAnchorDist);
            int splitYGap = Math.Max(6, w + 4);
            int backThreshold = Math.Max(6, xSpan / 16);

            bool SegsCross(Cell a, Cell b, Cell c, Cell d)
            {
                long Cross(Cell p, Cell q, Cell r) => (long)(q.X - p.X) * (r.Y - p.Y) - (long)(q.Y - p.Y) * (r.X - p.X);
                long d1 = Cross(a, b, c), d2 = Cross(a, b, d);
                long d3 = Cross(c, d, a), d4 = Cross(c, d, b);
                return ((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0));
            }
            int CountCrossings(Cell[] p)
            {
                int cnt = 0;
                for (int i = 0; i < nnEdges.Count; i++)
                    for (int j = i + 1; j < nnEdges.Count; j++)
                    {
                        var e1 = nnEdges[i];
                        var e2 = nnEdges[j];
                        if (e1.A == e2.A || e1.A == e2.B || e1.B == e2.A || e1.B == e2.B) continue;
                        if (SegsCross(p[e1.A], p[e1.B], p[e2.A], p[e2.B])) cnt++;
                    }
                return cnt;
            }
            bool AngleOk(Cell anchor, Cell a, Cell b, double maxCos)
            {
                double ax = a.X - anchor.X, ay = a.Y - anchor.Y;
                double bx = b.X - anchor.X, by = b.Y - anchor.Y;
                double la = Math.Sqrt(ax * ax + ay * ay), lb = Math.Sqrt(bx * bx + by * by);
                return la >= 1.0 && lb >= 1.0 && (ax * bx + ay * by) / (la * lb) <= maxCos;
            }
            (int XLo, int XHi) LayerXRange(int li)
            {
                double t = ((li - 1) + 0.5) / Math.Max(1, numHiddenLayers);
                double colX = minX + t * (maxX - minX);
                double halfSpread = (1.0 - orderVal) * (xSpan * 0.48) + xSpan * (0.06 + 0.14 / Math.Max(1, numHiddenLayers));
                int xLo = ClampI(LlRound(colX - halfSpread), minX, maxX);
                int xHi = ClampI(LlRound(colX + halfSpread), xLo, maxX);
                return (xLo, xHi);
            }
            bool TryPlaceNode(Cell[] cand, byte[] hasPos, int nid, int xLo, int xHi, int yLo, int yHi, int d2ScalePct, ref FastRng r2)
            {
                xLo = ClampI(xLo, minX, maxX); xHi = ClampI(xHi, xLo, maxX);
                yLo = ClampI(yLo, minY, maxY); yHi = ClampI(yHi, yLo, maxY);
                int reqNodeD2 = (minNodeDist2 * d2ScalePct) / 100;
                for (int ptTry = 0; ptTry < 64; ptTry++)
                {
                    int cx = r2.Range(xLo, xHi);
                    int cy = r2.Range(yLo, yHi);
                    int dsx = cx - lv.Spawn.X, dsy = cy - lv.Spawn.Y;
                    int dgx = cx - lv.Goal.X, dgy = cy - lv.Goal.Y;
                    if (dsx * dsx + dsy * dsy < minAnchorDist2 || dgx * dgx + dgy * dgy < minAnchorDist2) continue;
                    bool far = true;
                    for (int prev = 1; prev < goalId; prev++)
                    {
                        if (hasPos[prev] == 0) continue;
                        int dxp = cx - cand[prev].X;
                        int dyp = cy - cand[prev].Y;
                        if (dxp * dxp + dyp * dyp < reqNodeD2) { far = false; break; }
                    }
                    if (far) { cand[nid] = new Cell(cx, cy); hasPos[nid] = 1; return true; }
                }
                return false;
            }

            int bestScoreLay = -1;
            Cell[] bestPos = new Cell[nodeCount];
            bestPos[0] = lv.Spawn;
            bestPos[goalId] = lv.Goal;

            for (int layTry = 0; layTry < 36; layTry++)
            {
                Cell[] cand = new Cell[nodeCount];
                byte[] hasPos = new byte[nodeCount];
                cand[0] = lv.Spawn; hasPos[0] = 1;
                cand[goalId] = lv.Goal; hasPos[goalId] = 1;

                bool ok = true;
                int xHalf = xSpan / 2;
                if (layers[1].Count >= 2)
                {
                    var r1 = LayerXRange(1);
                    int rxHi = orderVal > 0.35 ? Math.Min(lv.Bounds.X0 + xHalf, r1.XHi) : (lv.Bounds.X0 + xHalf);
                    ok = ok && TryPlaceNode(cand, hasPos, layers[1][0], minX, Math.Max(minX, rxHi), minY, Math.Max(minY, lv.Spawn.Y - splitYGap), 100, ref rng);
                    ok = ok && TryPlaceNode(cand, hasPos, layers[1][1], minX, Math.Max(minX, rxHi), Math.Min(maxY, lv.Spawn.Y + splitYGap), maxY, 100, ref rng);
                    if (ok && !AngleOk(lv.Spawn, cand[layers[1][0]], cand[layers[1][1]], 0.45)) ok = false;
                }
                if (ok && lastHidden.Count >= 2 && lastHidden[0] != layers[1][0])
                {
                    var rL = LayerXRange(numHiddenLayers);
                    int lxLo = orderVal > 0.35 ? Math.Max(lv.Bounds.X1 - xHalf, rL.XLo) : (lv.Bounds.X1 - xHalf);
                    ok = ok && TryPlaceNode(cand, hasPos, lastHidden[0], Math.Min(maxX, lxLo), maxX, minY, Math.Max(minY, lv.Goal.Y - splitYGap), 100, ref rng);
                    ok = ok && TryPlaceNode(cand, hasPos, lastHidden[1], Math.Min(maxX, lxLo), maxX, Math.Min(maxY, lv.Goal.Y + splitYGap), maxY, 100, ref rng);
                    if (ok && !AngleOk(lv.Goal, cand[lastHidden[0]], cand[lastHidden[1]], 0.45)) ok = false;
                }
                for (int nid = 1; nid < goalId && ok; nid++)
                {
                    if (hasPos[nid] != 0) continue;
                    var rx = LayerXRange(nodeLayer[nid]);
                    if (!TryPlaceNode(cand, hasPos, nid, rx.XLo, rx.XHi, minY, maxY, 100, ref rng))
                        ok = TryPlaceNode(cand, hasPos, nid, minX, maxX, minY, maxY, 68, ref rng);
                }
                if (!ok) continue;

                int cL = 0, cM = 0, cR = 0, yTop = 0, yBot = 0;
                for (int nid = 1; nid < goalId; nid++)
                {
                    int x = cand[nid].X;
                    int y = cand[nid].Y;
                    if (x < lv.Bounds.X0 + xSpan / 3) cL++;
                    else if (x < lv.Bounds.X0 + (xSpan * 2) / 3) cM++;
                    else cR++;
                    if (y < yMid) yTop++; else yBot++;
                }
                if (cL == 0 || cM == 0 || cR == 0 || yTop == 0 || yBot == 0) continue;

                double minD2Sum = 0.0;
                for (int i = 1; i < goalId; i++)
                {
                    int bestD2 = int.MaxValue;
                    for (int j = 1; j < goalId; j++)
                    {
                        if (i == j) continue;
                        int ddx = cand[i].X - cand[j].X;
                        int ddy = cand[i].Y - cand[j].Y;
                        int d2 = ddx * ddx + ddy * ddy;
                        if (d2 < bestD2) bestD2 = d2;
                    }
                    minD2Sum += Math.Sqrt(bestD2);
                }
                int crCnt = CountCrossings(cand);
                int backEdges = 0;
                for (int ei = 0; ei < nnEdges.Count; ei++)
                {
                    var e = nnEdges[ei];
                    if (e.A == 0 || e.B == goalId) continue;
                    if (cand[e.B].X < cand[e.A].X - backThreshold) backEdges++;
                }
                double scrambleWeight = 1.0 - orderVal * 0.75;
                double spreadScore = (minD2Sum / Math.Max(1, goalId - 1)) * 0.65;
                int sc = LlRound(
                    crCnt * (2.2 + scrambleWeight * 1.4) +
                    backEdges * (0.9 + scrambleWeight * 1.8) +
                    spreadScore);
                if (sc > bestScoreLay)
                {
                    bestScoreLay = sc;
                    bestPos = cand;
                }
            }
            if (bestScoreLay < 0) { lv.FailReason = "could not scatter neural nodes"; return false; }
            Cell[] pos = bestPos;

            // 3) Carve 2D Minecraft-cave style using dual-frequency contrast-stretched fBm
            float[] macroCache = new float[N];
            float[] detailCache = new float[N];
            for (int i = 0; i < N; i++) macroCache[i] = -99f;
            double macroFreq = 0.24 / Math.Max(2.2, (double)w);
            double detailFreq = 0.85 / Math.Max(2.2, (double)w);
            double warpFreq = 0.30 / Math.Max(2.2, (double)w);

            double GetCaveNoise(int x, int y)
            {
                int idx = y * W + x;
                float mv = macroCache[idx];
                if (mv < -10f)
                {
                    mv = (float)Fbm2(x * macroFreq, y * macroFreq, 13u);
                    float dv = (float)Fbm2(x * detailFreq + 53.7, y * detailFreq + 29.1, 71u);
                    macroCache[idx] = mv;
                    detailCache[idx] = dv;
                }
                return mv * 0.68 + detailCache[idx] * 0.32;
            }

            double baseEdgeR = Math.Max(1.12, w * 0.48);
            double baseNodeR = Math.Max(lv.RoomR + 0.6, w * 0.96 + 0.5);
            double rEdgeMin = Math.Max(1.05, w * 0.30);

            double[] nodeRad = new double[nodeCount];
            bool[] nodePillar = new bool[nodeCount];
            for (int nid = 0; nid < nodeCount; nid++)
            {
                bool isAnchor = (nid == 0 || nid == goalId);
                double r = isAnchor
                    ? Math.Max(lv.RoomR + 0.4, w * 0.90)
                    : baseNodeR * rng.RangeD(0.80, 1.50);
                nodeRad[nid] = r;
                nodePillar[nid] = (!isAnchor && r >= 5.0 && rng.NextDouble() < 0.45);
            }

            // Carve organic Minecraft cheese chambers at every node
            for (int nid = 0; nid < nodeCount; nid++)
            {
                double nr = nodeRad[nid];
                Cell c = pos[nid];
                bool isAnchor = (nid == 0 || nid == goalId);
                double nAmp = nr * (isAnchor ? (0.18 * roughVal) : (0.58 * roughVal));
                double maxR = nr + nAmp + 1.5;
                double maxR2 = maxR * maxR;
                int x0 = Math.Max(1, (int)Math.Floor(c.X - maxR));
                int x1 = Math.Min(W - 2, (int)Math.Ceiling(c.X + maxR));
                int y0 = Math.Max(1, (int)Math.Floor(c.Y - maxR));
                int y1 = Math.Min(H - 2, (int)Math.Ceiling(c.Y + maxR));
                for (int y = y0; y <= y1; y++)
                {
                    for (int x = x0; x <= x1; x++)
                    {
                        double dx = x - c.X, dy = y - c.Y;
                        double d2 = dx * dx + dy * dy;
                        if (d2 > maxR2) continue;
                        double rad = Math.Max(2.0, nr + GetCaveNoise(x, y) * nAmp);
                        if (d2 <= rad * rad) lv.Cells[lv.Idx(x, y)] = Air;
                    }
                }
            }

            // Carve straight-line neural edges with organic cavern swelling, pinching, and subtle wall warp
            for (int ei = 0; ei < nnEdges.Count; ei++)
            {
                Cell a = pos[nnEdges[ei].A];
                Cell b = pos[nnEdges[ei].B];
                double dx = b.X - a.X;
                double dy = b.Y - a.Y;
                double len2 = Math.Max(1.0, dx * dx + dy * dy);
                double len = Math.Sqrt(len2);
                double nx = -dy / len, ny = dx / len;
                double edgeBase = baseEdgeR * rng.RangeD(0.84, 1.24);
                double nAmp = edgeBase * (0.78 * roughVal);
                double warpAmp = Math.Min(w * 0.42, 3.0) * Math.Min(1.4, roughVal);
                double maxR = edgeBase + nAmp + 1.5;
                double maxR2 = maxR * maxR;
                double bboxPad = maxR + warpAmp;
                double bboxPad2 = bboxPad * bboxPad;

                int x0 = Math.Max(1, (int)Math.Floor(Math.Min(a.X, b.X) - bboxPad));
                int x1 = Math.Min(W - 2, (int)Math.Ceiling(Math.Max(a.X, b.X) + bboxPad));
                int y0 = Math.Max(1, (int)Math.Floor(Math.Min(a.Y, b.Y) - bboxPad));
                int y1 = Math.Min(H - 2, (int)Math.Ceiling(Math.Max(a.Y, b.Y) + bboxPad));

                for (int y = y0; y <= y1; y++)
                {
                    for (int x = x0; x <= x1; x++)
                    {
                        double t = ClampD(((x - a.X) * dx + (y - a.Y) * dy) / len2, 0.0, 1.0);
                        double taper = 4.0 * t * (1.0 - t);
                        double cx0 = a.X + dx * t;
                        double cy0 = a.Y + dy * t;
                        double quickEx = x - cx0, quickEy = y - cy0;
                        if (quickEx * quickEx + quickEy * quickEy > bboxPad2) continue;

                        double wobble = warpAmp > 0.05 ? (Fbm2(x * warpFreq + 19.3, y * warpFreq + 7.7, 97u) * warpAmp * taper) : 0.0;
                        double cx = cx0 + nx * wobble;
                        double cy = cy0 + ny * wobble;
                        double ex = x - cx, ey = y - cy;
                        double d2 = ex * ex + ey * ey;
                        if (d2 > maxR2) continue;
                        double r = ClampD(edgeBase + GetCaveNoise(x, y) * nAmp, rEdgeMin, maxR);
                        if (d2 <= r * r) lv.Cells[lv.Idx(x, y)] = Air;
                    }
                }
            }

            // Thin safety spine guarantees strict straight-line walkability without erasing cave pinches
            byte[] scratch = new byte[N];
            var touched = new List<int>(N / 4);
            int minSpineW = Math.Max(2, (w + 1) / 2);
            for (int ei = 0; ei < nnEdges.Count; ei++)
            {
                Cell a = pos[nnEdges[ei].A];
                Cell b = pos[nnEdges[ei].B];
                var line = new List<Cell> { a };
                AppendLine(a.X, a.Y, b.X, b.Y, line);
                CarvePath(lv.Cells, W, H, line, minSpineW, 0.0, ref rng, scratch, touched);
            }

            // 4) Carve Branches organic Minecraft cheese pockets / side alcoves into empty rock space
            var hiddenIds = new List<int>(nodeCount);
            for (int nid = 1; nid < goalId; nid++) hiddenIds.Add(nid);
            hiddenIds = hiddenIds.OrderBy(id => pos[id].X).ToList();

            var alcoveTips = new List<Cell>();
            int branchTarget = ClampI(P.Branches, 0, hiddenIds.Count);
            if (branchTarget > 0 && hiddenIds.Count > 0)
            {
                var shuffled = new List<int>(hiddenIds);
                Shuffle(shuffled, ref rng);
                int bLenLo = Math.Max(5, w * 2);
                int bLenHi = Math.Max(bLenLo + 4, w * 5);
                for (int bi = 0; bi < branchTarget && bi < shuffled.Count; bi++)
                {
                    Cell from = pos[shuffled[bi]];
                    Cell bestTo = new Cell(-1, -1);
                    int bestSolid = -1;
                    for (int dt = 0; dt < 10; dt++)
                    {
                        double ang = rng.RangeD(0.0, 6.28318530718);
                        double dist = rng.RangeD(bLenLo, bLenHi);
                        int tx = ClampI(LlRound(from.X + Math.Cos(ang) * dist), lv.Bounds.X0 + 2, lv.Bounds.X1 - 2);
                        int ty = ClampI(LlRound(from.Y + Math.Sin(ang) * dist), lv.Bounds.Y0 + 1, lv.Bounds.Y1 - 1);
                        if (Math.Abs(tx - from.X) + Math.Abs(ty - from.Y) < Math.Max(4, w + 1)) continue;
                        int solidCnt = 0;
                        int rChk = Math.Max(2, w + 1);
                        for (int yy = Math.Max(1, ty - rChk); yy <= Math.Min(H - 2, ty + rChk); yy++)
                            for (int xx = Math.Max(1, tx - rChk); xx <= Math.Min(W - 2, tx + rChk); xx++)
                                if (lv.Cells[lv.Idx(xx, yy)] == Solid) solidCnt++;
                        if (solidCnt > bestSolid) { bestSolid = solidCnt; bestTo = new Cell(tx, ty); }
                    }
                    if (bestTo.X < 0) continue;

                    double bdx = bestTo.X - from.X;
                    double bdy = bestTo.Y - from.Y;
                    double blen2 = Math.Max(1.0, bdx * bdx + bdy * bdy);
                    double bBaseR = Math.Max(1.1, w * 0.38);
                    double bAmp = bBaseR * 0.72 * roughVal;
                    double bMax = bBaseR + bAmp + 1.0;
                    double bMax2 = bMax * bMax;
                    int bPad = (int)Math.Ceiling(bMax);
                    for (int y = Math.Max(1, Math.Min(from.Y, bestTo.Y) - bPad);
                         y <= Math.Min(H - 2, Math.Max(from.Y, bestTo.Y) + bPad); y++)
                    {
                        for (int x = Math.Max(1, Math.Min(from.X, bestTo.X) - bPad);
                             x <= Math.Min(W - 2, Math.Max(from.X, bestTo.X) + bPad); x++)
                        {
                            double t = ClampD(((x - from.X) * bdx + (y - from.Y) * bdy) / blen2, 0.0, 1.0);
                            double ex = x - (from.X + bdx * t), ey = y - (from.Y + bdy * t);
                            double d2 = ex * ex + ey * ey;
                            if (d2 > bMax2) continue;
                            double r = ClampD(bBaseR + GetCaveNoise(x, y) * bAmp, rEdgeMin, bMax);
                            if (d2 <= r * r) lv.Cells[lv.Idx(x, y)] = Air;
                        }
                    }
                    var cl = new List<Cell> { from };
                    AppendLine(from.X, from.Y, bestTo.X, bestTo.Y, cl);
                    CarvePath(lv.Cells, W, H, cl, Math.Max(2, (w + 1) / 2), 0.0, ref rng, scratch, touched);

                    double tipR = Math.Max(2.6, w * 0.92) * rng.RangeD(0.85, 1.40);
                    double tAmp = tipR * 0.58 * roughVal;
                    double maxR = tipR + tAmp + 1.2;
                    for (int y = Math.Max(1, (int)Math.Floor(bestTo.Y - maxR));
                         y <= Math.Min(H - 2, (int)Math.Ceiling(bestTo.Y + maxR)); y++)
                    {
                        for (int x = Math.Max(1, (int)Math.Floor(bestTo.X - maxR));
                             x <= Math.Min(W - 2, (int)Math.Ceiling(bestTo.X + maxR)); x++)
                        {
                            double dx = x - bestTo.X, dy = y - bestTo.Y;
                            double rad = Math.Max(2.0, tipR + GetCaveNoise(x, y) * tAmp);
                            if (dx * dx + dy * dy <= rad * rad) lv.Cells[lv.Idx(x, y)] = Air;
                        }
                    }
                    alcoveTips.Add(bestTo);
                }
            }

            // Add organic solid rock pillars inside large cheese chambers (Minecraft cavern feel!)
            int pillarR = ClampI(w / 3, 1, 2);
            for (int nid = 0; nid < nodeCount; nid++)
            {
                if (!nodePillar[nid]) continue;
                Cell c = pos[nid];
                for (int dy = -pillarR - 1; dy <= pillarR + 1; dy++)
                {
                    for (int dx = -pillarR - 1; dx <= pillarR + 1; dx++)
                    {
                        int px = c.X + dx, py = c.Y + dy;
                        if (px <= 1 || px >= W - 2 || py <= 1 || py >= H - 2) continue;
                        double r = pillarR + 0.35 + GetCaveNoise(px, py) * 0.7;
                        if (dx * dx + dy * dy <= r * r)
                            lv.Cells[lv.Idx(px, py)] = Solid;
                    }
                }
            }

            // Place 3 distinct Landmark Chambers across left/mid/right
            int lmCount = Math.Min(3, hiddenIds.Count);
            for (int i = 0; i < lmCount; i++)
            {
                int idx = lmCount == 1 ? 0 : (i * (hiddenIds.Count - 1)) / (lmCount - 1);
                Cell c = pos[hiddenIds[idx]];
                var kind = (i % 3 == 0) ? LandmarkKind.Rotunda
                         : (i % 3 == 1) ? LandmarkKind.PillarHub
                                        : LandmarkKind.TwinGallery;
                CarveLandmark(lv, kind, lv.BandOf(c.X), c);
            }

            void CarveDisc(int cx, int cy, int r)
            {
                for (int y = Math.Max(1, cy - r); y <= Math.Min(H - 2, cy + r); y++)
                    for (int x = Math.Max(1, cx - r); x <= Math.Min(W - 2, cx + r); x++)
                        if ((x - cx) * (x - cx) + (y - cy) * (y - cy) <= r * r + 1)
                            lv.Cells[lv.Idx(x, y)] = Air;
            }
            CarveDisc(lv.Spawn.X, lv.Spawn.Y, lv.RoomR);
            CarveDisc(lv.Goal.X, lv.Goal.Y, lv.RoomR);

            // 5) Interior organic boulder-fall cave-in gates along shortest route (never near Spawn/Goal!)
            int BfsShortest(out int[] distOut, out int[] parentOut)
            {
                distOut = new int[N];
                parentOut = new int[N];
                for (int i = 0; i < N; i++) { distOut[i] = -1; parentOut[i] = -1; }
                int[] q = new int[N];
                int head = 0, tail = 0;
                int si = lv.Idx(lv.Spawn);
                distOut[si] = 0;
                q[tail++] = si;
                int[] dx4 = { 1, -1, 0, 0 };
                int[] dy4 = { 0, 0, 1, -1 };
                while (head < tail)
                {
                    int cur = q[head++];
                    int cx = cur % W, cy = cur / W;
                    int nd = distOut[cur] + 1;
                    for (int d = 0; d < 4; d++)
                    {
                        int nx = cx + dx4[d], ny = cy + dy4[d];
                        if (nx < 1 || ny < 1 || nx >= W - 1 || ny >= H - 1) continue;
                        int ni = ny * W + nx;
                        if (lv.Cells[ni] == Solid || distOut[ni] >= 0) continue;
                        distOut[ni] = nd;
                        parentOut[ni] = cur;
                        q[tail++] = ni;
                    }
                }
                return distOut[lv.Idx(lv.Goal)];
            }

            int dxGoalSpan = Math.Max(1, lv.Goal.X - lv.Spawn.X);
            int targetL = (int)(dxGoalSpan * 1.48);
            int gateHalfThick = ClampI(w / 2, 1, 4);
            int gateHalfSpan = ClampI(w + 2, 4, 11);
            int gateMinGain = Math.Max(6, w * 2);

            for (int gate = 0; gate < 5; gate++)
            {
                int Lcur = BfsShortest(out _, out int[] pCur);
                if (Lcur < 0 || Lcur >= targetL) break;

                var spath = new List<int>();
                int cIdx = lv.Idx(lv.Goal);
                int spawnIdx = lv.Idx(lv.Spawn);
                while (cIdx >= 0 && cIdx != spawnIdx)
                {
                    spath.Add(cIdx);
                    cIdx = pCur[cIdx];
                }
                if (spath.Count < Math.Max(24, w * 6)) break;

                int bestGain = 0;
                List<(int Idx, byte Val)> bestRestore = null;
                int safeAnchor = lv.RoomR + Math.Max(9, w * 2 + 4);
                for (int ti = 0; ti < 12; ti++)
                {
                    int si = spath.Count / 6 + (ti * (spath.Count * 2 / 3)) / 12;
                    if (si >= spath.Count) continue;
                    int midIdx = spath[si];
                    int mx = midIdx % W, my = midIdx / W;
                    if (Math.Abs(mx - lv.Spawn.X) <= safeAnchor || Math.Abs(mx - lv.Goal.X) <= safeAnchor) continue;

                    var saved = new List<(int Idx, byte Val)>();
                    bool horizDir = (si + 2 < spath.Count && si >= 2) &&
                        Math.Abs((spath[si - 2] % W) - (spath[si + 2] % W)) >= Math.Abs((spath[si - 2] / W) - (spath[si + 2] / W));
                    for (int a = -gateHalfThick; a <= gateHalfThick; a++)
                    {
                        for (int b = -gateHalfSpan; b <= gateHalfSpan; b++)
                        {
                            int px = horizDir ? (mx + a) : (mx + b);
                            int py = horizDir ? (my + b) : (my + a);
                            if (px < 1 || py < 1 || px >= W - 1 || py >= H - 1) continue;
                            double na = (double)a / Math.Max(1, gateHalfThick);
                            double nb = (double)b / Math.Max(1, gateHalfSpan);
                            if (na * na + nb * nb * 0.72 > 1.05 + GetCaveNoise(px, py) * 0.45) continue;
                            int idx = py * W + px;
                            if (lv.Cells[idx] == Air)
                            {
                                saved.Add((idx, lv.Cells[idx]));
                                lv.Cells[idx] = Solid;
                            }
                        }
                    }
                    if (saved.Count == 0) continue;

                    int Lnew = BfsShortest(out _, out _);
                    int gain = Lnew >= 0 ? (Lnew - Lcur) : -1;
                    for (int i = 0; i < saved.Count; i++) lv.Cells[saved[i].Idx] = saved[i].Val;

                    if (Lnew >= 0 && gain >= gateMinGain && gain > bestGain && Lnew <= (int)(dxGoalSpan * 2.45))
                    {
                        bestGain = gain;
                        bestRestore = saved;
                    }
                }
                if (bestGain <= 0 || bestRestore == null) break;
                for (int i = 0; i < bestRestore.Count; i++) lv.Cells[bestRestore[i].Idx] = Solid;
            }


            lv.DistFromSpawn = Bfs4(lv, lv.Spawn);
            lv.DistFromGoal = Bfs4(lv, lv.Goal);
            lv.BaseLength = lv.DistFromSpawn[lv.Idx(lv.Goal)];
            if (lv.BaseLength < 0) { lv.FailReason = "spawn cannot reach goal"; return false; }

            double dxSpan = Math.Max(1.0, lv.Goal.X - lv.Spawn.X);
            double tort = lv.BaseLength / dxSpan;
            if (tort < 1.04 || tort > 2.65) { lv.FailReason = "tortuosity outside speedrun band"; return false; }

            int cr = w >= 3 ? 1 : 0;
            byte[] clr = new byte[N];
            byte[] blocked = new byte[N];
            byte[] edgeBlocked = new byte[N];
            for (int y = 1; y < H - 1; y++)
                for (int x = 1; x < W - 1; x++)
                {
                    bool open = true;
                    for (int dy = -cr; dy <= cr && open; dy++)
                        for (int dx2 = -cr; dx2 <= cr; dx2++)
                            if (!lv.IsAir(x + dx2, y + dy)) { open = false; break; }
                    clr[lv.Idx(x, y)] = open ? (byte)1 : (byte)0;
                }

            bool InRoom(Cell c)
            {
                int r = lv.RoomR + 2;
                return (Math.Abs(c.X - lv.Spawn.X) <= r && Math.Abs(c.Y - lv.Spawn.Y) <= r) ||
                       (Math.Abs(c.X - lv.Goal.X) <= r && Math.Abs(c.Y - lv.Goal.Y) <= r);
            }

            int sep = Math.Max(5, 2 * w);
            int edgeSep = Math.Max(1, cr + 1);
            void MarkMask(byte[] mask, Cell c, int rad)
            {
                for (int y = Math.Max(0, c.Y - rad + 1); y <= Math.Min(H - 1, c.Y + rad - 1); y++)
                    for (int x = Math.Max(0, c.X - rad + 1); x <= Math.Min(W - 1, c.X + rad - 1); x++)
                        mask[lv.Idx(x, y)] = 1;
            }

            var bandCells = new List<Cell>[K];
            for (int k = 0; k < K; k++) bandCells[k] = new List<Cell>();
            var allClear = new List<Cell>();
            for (int y = 1; y < H - 1; y++)
                for (int x = 1; x < W - 1; x++)
                {
                    int i = lv.Idx(x, y);
                    if (clr[i] == 0 || lv.DistFromSpawn[i] < 0 || InRoom(new Cell(x, y))) continue;
                    bandCells[lv.BandOf(x)].Add(new Cell(x, y));
                    allClear.Add(new Cell(x, y));
                }

            int DetourOf(Cell c)
            {
                int i = lv.Idx(c);
                return lv.DistFromSpawn[i] + lv.DistFromGoal[i] - lv.BaseLength;
            }

            byte[] nearAlcove = new byte[N];
            for (int t = 0; t < alcoveTips.Count; t++)
            {
                Cell tip = alcoveTips[t];
                for (int y = Math.Max(1, tip.Y - 3); y <= Math.Min(H - 2, tip.Y + 3); y++)
                    for (int x = Math.Max(1, tip.X - 3); x <= Math.Min(W - 2, tip.X + 3); x++)
                        nearAlcove[lv.Idx(x, y)] = 1;
            }

            int t1 = P.T1 >= 0 ? P.T1 : K;
            int t2 = P.T2 >= 0 ? P.T2 : Math.Max(2, K / 2 + 1);
            int t3 = P.T3 >= 0 ? P.T3 : Math.Max(1, K / 3);
            int tf = P.F >= 0 ? P.F : Math.Max(1, K / 3);

            (double Lo, double Hi) TierDet(Tier t)
            {
                switch (t)
                {
                    case Tier.F: return (0.0, Math.Max(4.0, 0.35 * u));
                    case Tier.T1: return (0.0, Math.Max(6.0, 0.50 * u));
                    case Tier.T2: return (Math.Max(3.0, 0.20 * u), Math.Max(12.0, 0.90 * u));
                    default: return (Math.Max(6.0, 0.40 * u), Math.Max(22.0, 1.80 * u));
                }
            }

            var reqs = new List<(Tier Tier, int Band)>();
            var pool = new List<int>();
            void AddReqs(Tier t, int count, ref FastRng r)
            {
                pool.Clear();
                for (int i = 0; i < count; i++)
                {
                    if (pool.Count == 0)
                    {
                        for (int b = 0; b < K; b++) pool.Add(b);
                        Shuffle(pool, ref r);
                    }
                    int last = pool[pool.Count - 1];
                    pool.RemoveAt(pool.Count - 1);
                    reqs.Add((t, last));
                }
            }
            AddReqs(Tier.T3, t3, ref rng); AddReqs(Tier.T2, t2, ref rng); AddReqs(Tier.F, tf, ref rng); AddReqs(Tier.T1, t1, ref rng);

            for (int ri = 0; ri < reqs.Count; ri++)
            {
                var rq = reqs[ri];
                var ti = TierDet(rq.Tier);
                Cell chosen = new Cell(-1, -1);
                double bestSc = -1e18;
                for (int off = 0; off < K && chosen.X < 0; off++)
                {
                    for (int sgn = off == 0 ? 1 : -1; sgn <= 1; sgn += 2)
                    {
                        int b = rq.Band + sgn * off;
                        if (b < 0 || b >= K) continue;
                        var list = bandCells[b];
                        for (int ciIdx = 0; ciIdx < list.Count; ciIdx++)
                        {
                            Cell c = list[ciIdx];
                            int ci = lv.Idx(c);
                            if (blocked[ci] != 0) continue;
                            int dt = DetourOf(c);
                            if (dt < ti.Lo || dt > ti.Hi) continue;
                            double sc = (nearAlcove[ci] != 0 ? 6.0 : 0.0) + rng.NextDouble() * 3.0;
                            if (sc > bestSc) { bestSc = sc; chosen = c; }
                        }
                        if (chosen.X >= 0) break;
                    }
                }
                if (chosen.X < 0)
                {
                    double bestV = 1e18;
                    for (int ciIdx = 0; ciIdx < allClear.Count; ciIdx++)
                    {
                        Cell c = allClear[ciIdx];
                        if (blocked[lv.Idx(c)] != 0) continue;
                        int dt = DetourOf(c);
                        double v = Math.Max(0.0, Math.Max(ti.Lo - dt, dt - ti.Hi)) + rng.NextDouble() * 0.5;
                        if (v < bestV) { bestV = v; chosen = c; }
                    }
                }
                if (chosen.X < 0) { lv.FailReason = "could not place socket"; return false; }
                lv.Sockets.Add(new Socket
                {
                    Id = lv.Sockets.Count, Tier = rq.Tier, Cell = chosen,
                    Band = lv.BandOf(chosen.X), Required = false, Detour = DetourOf(chosen), Edge = -1
                });
                MarkMask(blocked, chosen, sep);
            }

            lv.Need = Math.Min(P.Need >= 0 ? P.Need : (K + 1) / 2, t1 + t2 + t3);
            var byBand = new List<int>[K];
            for (int k = 0; k < K; k++) byBand[k] = new List<int>();
            for (int i = 0; i < lv.Sockets.Count; i++)
                if (lv.Sockets[i].Tier != Tier.F) byBand[lv.Sockets[i].Band].Add(lv.Sockets[i].Id);
            for (int k = 0; k < K; k++)
                byBand[k] = byBand[k].OrderByDescending(id => lv.Sockets[id].Detour).ToList();
            int picked = 0;
            while (picked < lv.Need)
            {
                bool any = false;
                for (int b = 0; b < K && picked < lv.Need; b++)
                {
                    if (byBand[b].Count == 0) continue;
                    int id = byBand[b][byBand[b].Count - 1];
                    byBand[b].RemoveAt(byBand[b].Count - 1);
                    lv.Sockets[id].Required = true;
                    picked++; any = true;
                }
                if (!any) break;
            }

            // Clearance-aware tunnel scan
            int maxRunGlobal = Math.Max(14 + 2 * cr, 2 * w + 10);
            var tuns = new List<Tun>();
            for (int ai = 0; ai < allClear.Count; ai++)
            {
                Cell a = allClear[ai];
                for (int d = 0; d < 4; d++)
                {
                    int k = 1;
                    while (k <= cr + 1)
                    {
                        int x = a.X + Dx4[d] * k, y = a.Y + Dy4[d] * k;
                        if (x < 1 || y < 1 || x > W - 2 || y > H - 2) { k = -1; break; }
                        if (lv.Cells[lv.Idx(x, y)] == Solid) break;
                        k++;
                    }
                    if (k < 0 || k > cr + 1) continue;
                    int rock = 0;
                    while (k <= maxRunGlobal)
                    {
                        int x = a.X + Dx4[d] * k, y = a.Y + Dy4[d] * k;
                        if (x < 1 || y < 1 || x > W - 2 || y > H - 2) { rock = 0; break; }
                        if (lv.Cells[lv.Idx(x, y)] == Air) break;
                        rock++; k++;
                    }
                    if (rock < 1 || k > maxRunGlobal) continue;
                    int run = k + cr - 1;
                    int bx = a.X + Dx4[d] * (k + cr), by = a.Y + Dy4[d] * (k + cr);
                    if (run > maxRunGlobal || bx < 1 || by < 1 || bx > W - 2 || by > H - 2) continue;
                    int bi = lv.Idx(bx, by);
                    if (lv.Cells[bi] == Air && clr[bi] != 0 && lv.DistFromSpawn[bi] >= 0 && !InRoom(new Cell(bx, by)))
                        tuns.Add(new Tun(a, new Cell(bx, by), run, Dx4[d], Dy4[d]));
                }
            }

            byte[] reserved = new byte[N];
            bool Footprint(Tun t, List<Cell> affected, List<Cell> center)
            {
                for (int k = 1; k <= t.Run; k++)
                {
                    int cx = t.A.X + t.Dx * k, cy = t.A.Y + t.Dy * k;
                    if (center != null) center.Add(new Cell(cx, cy));
                    for (int r = -cr; r <= cr; r++)
                    {
                        int x = cx + (-t.Dy) * r, y = cy + t.Dx * r;
                        if (x < 1 || y < 1 || x > W - 2 || y > H - 2) return false;
                        int idx = lv.Idx(x, y);
                        if (reserved[idx] != 0) return false;
                        if (lv.Cells[idx] == Solid && affected != null) affected.Add(new Cell(x, y));
                    }
                }
                return true;
            }

            int RankOf(Tier t) => t == Tier.T3 ? 0 : t == Tier.T2 ? 1 : t == Tier.F ? 2 : 3;
            var order = Enumerable.Range(0, lv.Sockets.Count)
                                  .OrderBy(id => RankOf(lv.Sockets[id].Tier))
                                  .ToList();

            var retArcs = new ArcGraph(N);
            int[] dRet = (int[])lv.DistFromSpawn.Clone();
            int curRetLen = lv.BaseLength;
            int minBase = Math.Max(2, (int)(0.015 * lv.BaseLength));
            int t3Cap = Math.Max(16, (int)(0.52 * lv.BaseLength));
            var validEnds = new List<Cell>(allClear.Count);
            var lineTmp = new List<Cell>();

            for (int oi = 0; oi < order.Count; oi++)
            {
                Socket sk = lv.Sockets[order[oi]];
                bool fwd = sk.Tier == Tier.F;
                int minIdeal = sk.Tier == Tier.T3 ? Math.Max(minBase, (int)(0.14 * lv.BaseLength))
                             : sk.Tier == Tier.T2 ? Math.Max(minBase, (int)(0.09 * lv.BaseLength))
                                                  : Math.Max(minBase, (int)(0.04 * lv.BaseLength));

                int SingleSave(Cell a, Cell b, int cost)
                {
                    int ia = lv.Idx(a), ib = lv.Idx(b);
                    return fwd ? lv.BaseLength - (lv.DistFromSpawn[ia] + cost + lv.DistFromGoal[ib])
                               : lv.BaseLength - (lv.DistFromGoal[ia] + cost + lv.DistFromSpawn[ib]);
                }
                int ChainGain(Cell a, Cell b, int cost, int singleSave)
                {
                    if (fwd) return singleSave;
                    int via = lv.DistFromGoal[lv.Idx(a)] + cost + dRet[lv.Idx(b)];
                    return Math.Max(0, curRetLen - via);
                }
                int BandDist(Cell a, Cell b)
                    => Math.Min(Math.Abs(lv.BandOf(a.X) - sk.Band), Math.Abs(lv.BandOf(b.X) - sk.Band));
                double FunScoreCand(int sv, int cg, int bd, int det, ref FastRng r2)
                {
                    double evRatio = Math.Min(3.0, (double)sv / Math.Max(1, det));
                    double sc = cg * 1.45 + sv * 0.55 + evRatio * 14.0 - bd * 18.0;
                    if (sv >= det) sc += 12.0;
                    if (sv < minIdeal) sc -= 22.0;
                    if (sk.Tier == Tier.T3 && sv > t3Cap) sc -= (sv - t3Cap) * 2.5;
                    return sc + r2.NextDouble() * 4.0;
                }

                var cands = new List<Cand>();
                ShortcutType type = ShortcutType.WallClear;

                if (sk.Tier == Tier.T1 || sk.Tier == Tier.F)
                {
                    type = (sk.Tier == Tier.T1 && rng.NextDouble() < 0.35) ? ShortcutType.OneWayDoor : ShortcutType.WallClear;
                    int maxRun = sk.Tier == Tier.F ? maxRunGlobal : (8 + 2 * cr);
                    for (int ti = 0; ti < tuns.Count; ti++)
                    {
                        Tun t = tuns[ti];
                        if (t.Run > maxRun || edgeBlocked[lv.Idx(t.A)] != 0 || edgeBlocked[lv.Idx(t.B)] != 0) continue;
                        int sv = SingleSave(t.A, t.B, t.Run + 1);
                        if (sv < minBase || !Footprint(t, null, null)) continue;
                        int cg = ChainGain(t.A, t.B, t.Run + 1, sv);
                        int bd = BandDist(t.A, t.B);
                        cands.Add(new Cand { A = t.A, B = t.B, Saving = sv, ChainGain = cg, Run = t.Run, Dx = t.Dx, Dy = t.Dy, BandDist = bd, Score = FunScoreCand(sv, cg, bd, sk.Detour, ref rng) });
                    }
                    if (cands.Count == 0)
                    {
                        for (int ti = 0; ti < tuns.Count; ti++)
                        {
                            Tun t = tuns[ti];
                            int sv = SingleSave(t.A, t.B, t.Run + 1);
                            if (sv < 2 || !Footprint(t, null, null)) continue;
                            int cg = ChainGain(t.A, t.B, t.Run + 1, sv);
                            int bd = BandDist(t.A, t.B);
                            cands.Add(new Cand { A = t.A, B = t.B, Saving = sv, ChainGain = cg, Run = t.Run, Dx = t.Dx, Dy = t.Dy, BandDist = bd, Score = FunScoreCand(sv, cg, bd, sk.Detour, ref rng) });
                        }
                    }
                }
                else
                {
                    type = sk.Tier == Tier.T2 ? ShortcutType.RafterJumpPad : ShortcutType.Teleporter;
                    int cost = sk.Tier == Tier.T2 ? 4 : 1;
                    double jumpMax = Math.Max(8.0, 1.4 * u);
                    double maxSq = jumpMax * jumpMax, minSq = sk.Tier == Tier.T2 ? 16.0 : u * u;
                    validEnds.Clear();
                    for (int ci = 0; ci < allClear.Count; ci++)
                        if (edgeBlocked[lv.Idx(allClear[ci])] == 0) validEnds.Add(allClear[ci]);

                    for (int tr = 0; tr < 5000 && validEnds.Count > 0 && cands.Count < 96; tr++)
                    {
                        Cell a = validEnds[rng.NextInt(validEnds.Count)];
                        Cell b = validEnds[rng.NextInt(validEnds.Count)];
                        double dx2 = a.X - b.X, dy2 = a.Y - b.Y, dSq = dx2 * dx2 + dy2 * dy2;
                        if (sk.Tier == Tier.T2 ? (dSq > maxSq || dSq < minSq) : (dSq < minSq)) continue;
                        int sv = SingleSave(a, b, cost);
                        if (sv < minBase) continue;
                        if (sk.Tier == Tier.T3 && sv > (int)(0.55 * lv.BaseLength) && cands.Count >= 8) continue;
                        if (sk.Tier == Tier.T2)
                        {
                            lineTmp.Clear();
                            AppendLine(a.X, a.Y, b.X, b.Y, lineTmp);
                            int rock = 0;
                            for (int li = 0; li < lineTmp.Count; li++) if (lv.Cells[lv.Idx(lineTmp[li])] == Solid) rock++;
                            if (rock < 2) continue;
                        }
                        int cg = ChainGain(a, b, cost, sv);
                        int bd = BandDist(a, b);
                        cands.Add(new Cand { A = a, B = b, Saving = sv, ChainGain = cg, BandDist = bd, Score = FunScoreCand(sv, cg, bd, sk.Detour, ref rng) });
                    }
                }
                if (cands.Count == 0) { lv.FailReason = "no shortcut candidates for tier " + TierName(sk.Tier); return false; }

                cands = cands.OrderByDescending(c => c.Score).ToList();
                Cand pick = cands[rng.NextInt(Math.Min(2, cands.Count))];

                var e = new ShortcutEdge
                {
                    Id = lv.Edges.Count, Type = type, A = pick.A, B = pick.B, Forward = fwd,
                    Socket = sk.Id, Dx = pick.Dx, Dy = pick.Dy, BandDist = pick.BandDist,
                    ChainGain = pick.ChainGain, Saving = pick.Saving
                };
                if (type == ShortcutType.WallClear || type == ShortcutType.OneWayDoor)
                {
                    Footprint(new Tun(pick.A, pick.B, pick.Run, pick.Dx, pick.Dy), e.Affected, e.Center);
                    for (int k = 1; k <= pick.Run; k++)
                        for (int r = -cr; r <= cr; r++)
                            reserved[lv.Idx(pick.A.X + pick.Dx * k + (-pick.Dy) * r, pick.A.Y + pick.Dy * k + pick.Dx * r)] = 1;
                    e.Cost = pick.Run + 1;
                }
                else if (type == ShortcutType.RafterJumpPad)
                {
                    AppendLine(pick.A.X, pick.A.Y, pick.B.X, pick.B.Y, e.Flight);
                    e.Cost = 4;
                }
                else e.Cost = 1;

                sk.Edge = e.Id;
                MarkMask(edgeBlocked, pick.A, edgeSep);
                MarkMask(edgeBlocked, pick.B, edgeSep);
                lv.Edges.Add(e);

                if (!fwd)
                {
                    retArcs.Add(lv.Idx(e.B), lv.Idx(e.A), e.Cost);
                    if (e.Type == ShortcutType.WallClear) retArcs.Add(lv.Idx(e.A), lv.Idx(e.B), e.Cost);
                    curRetLen = Dijkstra(lv, lv.Spawn, lv.Goal, retArcs, out dRet, true);
                }
            }

            // Validation & Fun Score
            var rep = lv.Report;
            rep.Ok = true;
            void Check(bool pass, string label)
            {
                rep.Checks.Add(new ValidationCheck(pass, label));
                if (!pass) { rep.Ok = false; if (string.IsNullOrEmpty(lv.FailReason)) lv.FailReason = label; }
            }
            Check(lv.BaseLength > 0, "Spawn -> Goal traversable inbound (shortcuts sealed), length " + lv.BaseLength);
            for (int i = 0; i < lv.Sockets.Count; i++)
            {
                var s = lv.Sockets[i];
                if (s.Required) rep.RequiredCount++;
                if (lv.DistFromSpawn[lv.Idx(s.Cell)] >= 0) { rep.ReachableSockets++; if (s.Required) rep.ReachableRequired++; }
            }
            Check(rep.ReachableSockets == lv.Sockets.Count, "All " + lv.Sockets.Count + " sockets reachable inbound");
            Check(rep.ReachableRequired >= lv.Need, rep.ReachableRequired + " required sockets reachable (need " + lv.Need + ")");

            var fArcs = new ArcGraph(N);
            var reqArcs = new ArcGraph(N);
            var allArcs = new ArcGraph(N);
            for (int i = 0; i < lv.Edges.Count; i++)
            {
                var e = lv.Edges[i];
                if (e.Forward) AddEdgeArcs(lv, e, fArcs);
                else
                {
                    AddEdgeArcs(lv, e, allArcs);
                    if (lv.Sockets[e.Socket].Required) AddEdgeArcs(lv, e, reqArcs);
                }
            }
            rep.ReturnBase = lv.BaseLength;
            rep.InboundBase = lv.BaseLength;
            rep.InboundF = Dijkstra(lv, lv.Spawn, lv.Goal, fArcs, out _, false); rep.DijkstraRuns++;
            rep.ReturnReq = Dijkstra(lv, lv.Goal, lv.Spawn, reqArcs, out _, false); rep.DijkstraRuns++;
            rep.ReturnAll = Dijkstra(lv, lv.Goal, lv.Spawn, allArcs, out _, false); rep.DijkstraRuns++;
            Check(rep.ReturnBase >= 0 && rep.ReturnReq >= 0, "Goal -> Spawn traversable with no shortcuts (" + rep.ReturnBase + ") and required-only (" + rep.ReturnReq + ")");

            bool endsOk = true;
            for (int i = 0; i < lv.Edges.Count; i++)
            {
                var e = lv.Edges[i];
                foreach (var c in new[] { e.A, e.B })
                    for (int dy = -cr; dy <= cr; dy++)
                        for (int dx2 = -cr; dx2 <= cr; dx2++)
                            if (!lv.IsAir(c.X + dx2, c.Y + dy)) endsOk = false;
            }
            Check(endsOk, "All shortcut endpoints resolve to open AIR cells (clearance r=" + cr + ")");

            bool bij = true;
            for (int i = 0; i < lv.Sockets.Count; i++)
            {
                var s = lv.Sockets[i];
                if (s.Edge < 0 || s.Edge >= lv.Edges.Count || lv.Edges[s.Edge].Socket != s.Id) bij = false;
            }
            Check(bij, "Each puzzle socket is bound to exactly one shortcut edge");

            bool worth = true;
            int posEv = 0, bandSum = 0, isolatedSum = 0;
            for (int i = 0; i < lv.Edges.Count; i++)
            {
                var e = lv.Edges[i];
                int ia = lv.Idx(e.A), ib = lv.Idx(e.B);
                int bestLen = lv.BaseLength;
                if (e.Forward)
                {
                    bestLen = Math.Min(bestLen, lv.DistFromSpawn[ia] + e.Cost + lv.DistFromGoal[ib]);
                    if (e.Type == ShortcutType.WallClear) bestLen = Math.Min(bestLen, lv.DistFromSpawn[ib] + e.Cost + lv.DistFromGoal[ia]);
                }
                else
                {
                    bestLen = Math.Min(bestLen, lv.DistFromGoal[ia] + e.Cost + lv.DistFromSpawn[ib]);
                    if (e.Type == ShortcutType.WallClear) bestLen = Math.Min(bestLen, lv.DistFromGoal[ib] + e.Cost + lv.DistFromSpawn[ia]);
                    isolatedSum += Math.Max(0, lv.BaseLength - bestLen);
                }
                e.Saving = lv.BaseLength - bestLen;
                if (e.Saving < 1) worth = false;
                if (e.Saving >= lv.Sockets[e.Socket].Detour) posEv++;
                bandSum += e.BandDist;
            }
            Check(worth, "Every shortcut saves at least one step on its own");

            var fm = lv.Fun;
            fm.Tortuosity = tort;
            fm.AvgBandDist = lv.Edges.Count == 0 ? 0.0 : (double)bandSum / lv.Edges.Count;
            fm.PositiveEvRatio = lv.Edges.Count == 0 ? 0.0 : (double)posEv / lv.Edges.Count;
            double retRatio = (double)rep.ReturnAll / Math.Max(1, lv.BaseLength);
            double reqRatio = (double)rep.ReturnReq / Math.Max(1, lv.BaseLength);
            double totalSaved = Math.Max(0, lv.BaseLength - rep.ReturnAll);
            fm.ChainSynergy = isolatedSum > 0 ? ClampD(totalSaved / isolatedSum, 0.0, 1.0) : 0.0;
            fm.Compression = ClampI(LlRound((1.0 - ClampD((retRatio - 0.25) / 0.65, 0.0, 1.0)) * 75.0 + (1.0 - ClampD((reqRatio - 0.45) / 0.50, 0.0, 1.0)) * 25.0), 0, 100);
            fm.Synergy = ClampI(LlRound(ClampD(fm.ChainSynergy / 0.55, 0.0, 1.0) * 100.0), 0, 100);
            fm.Locality = ClampI(LlRound((1.0 - ClampD(fm.AvgBandDist / 3.0, 0.0, 1.0)) * 100.0), 0, 100);
            fm.RiskReward = ClampI(LlRound(fm.PositiveEvRatio * 100.0), 0, 100);
            fm.TortuosityScore = (tort >= 1.25 && tort <= 2.25) ? 100 : ClampI(LlRound(100.0 - Math.Min(Math.Abs(tort - 1.25), Math.Abs(tort - 2.25)) * 120.0), 25, 100);
            fm.LandmarkScore = ClampI(lv.Landmarks.Count * 35, 0, 100);
            fm.Overall = ClampI(LlRound(fm.Compression * 0.26 + fm.Synergy * 0.16 + fm.Locality * 0.20 + fm.RiskReward * 0.20 + fm.TortuosityScore * 0.10 + fm.LandmarkScore * 0.08), 0, 100);

            return rep.Ok;
        }

        // ==================== Public Entry Point ====================

        public static bool GenerateBest(Params P, out Level best, out string lastFailure)
        {
            best = null;
            lastFailure = "no valid attempt";
            int pool = Math.Max(1, P.Pool);
            int tries = Math.Max(1, P.Tries);
            bool haveBest = false;
            double bestScore = 0.0, bestOverlap = 0.0;
            int validFound = 0;

            for (int att = 0; att < tries && validFound < pool; att++)
            {
                var rng = new FastRng(MixSeed(P.Seed, att));
                if (GenerateFunAttempt(P, ref rng, out Level cur))
                {
                    validFound++;
                    double ov = RouteOverlap(cur);
                    double sc = cur.Fun.Overall - 25.0 * ov;
                    if (!haveBest || sc > bestScore)
                    {
                        bestScore = sc;
                        bestOverlap = ov;
                        best = cur;
                        haveBest = true;
                    }
                }
                else
                {
                    lastFailure = cur.FailReason;
                }
            }

            if (haveBest)
            {
                best.Fun.OverlapPct = (int)(bestOverlap * 100.0 + 0.5);
                best.MapHash = ComputeMapHash(best);
            }
            return haveBest;
        }

#if UNITY_5_3_OR_NEWER
        // ==================== Unity MonoBehaviour Component ====================

        [Header("1. Map Size & Seed")]
        [Tooltip("Fixed random seed. Same seed + settings always builds the exact same cave.")]
        public ulong seed = 4219UL;
        [Min(40)]
        [Tooltip("Map width in grid tiles (120 default; works smoothly up to 480+).")]
        public int width = 120;
        [Min(24)]
        [Tooltip("Map height in grid tiles (40 default; works smoothly up to 160+).")]
        public int height = 40;
        [Min(2)]
        [Tooltip("Base cave tunnel width in tiles (3 = cozy corridors, 7 = wide caverns).")]
        public int corridor = 3;

        [Header("2. Neural Network Graph")]
        [Min(3)]
        [Tooltip("Horizontal sections / layers across the map. More bands add deeper layers (auto-capped to fit width).")]
        public int bands = 6;
        [Min(2)]
        [Tooltip("Minimum cave hubs (nodes) per hidden layer (auto-capped to fit height).")]
        public int pathsMin = 2;
        [Min(2)]
        [Tooltip("Maximum cave hubs (nodes) per hidden layer (auto-capped to fit height).")]
        public int pathsMax = 3;
        [Tooltip("0.0 = hubs scrambled wildly across the whole map. 1.0 = hubs stay near neat layered columns.")]
        public double order = 0.5;
        [Tooltip("0.0 = fewer connections. 1.0 = dense crisscrossing straight edges and skip-layer chords.")]
        public double loopBias = 0.35;

        [Header("3. Cave Style")]
        [Tooltip("Cave wall roughness: 0.0 = crisp geometric pipes, 1.0 = organic Minecraft cave, 2.0 = jagged caverns.")]
        public double sharpness = 1.0;
        [Min(0)]
        [Tooltip("Extra side cheese-chamber alcoves branching into unexplored solid rock.")]
        public int branches = 4;

        // Legacy spline parameters kept hidden so existing serialized scenes stay intact
        [HideInInspector] public int controlPoints = 3;
        [HideInInspector] public double breakChancePct = 3.0;

        [Header("4. Shortcuts & Solver (-1 = Auto)")]
        [Tooltip("How many puzzle sockets are required to complete the map (-1 = auto).")]
        public int need = -1;
        [Tooltip("Count of Tier-1 wall/door shortcuts (-1 = auto).")]
        public int t1 = -1;
        [Tooltip("Count of Tier-2 jump shortcuts (-1 = auto).")]
        public int t2 = -1;
        [Tooltip("Count of Tier-3 teleporter shortcuts (-1 = auto).")]
        public int t3 = -1;
        [Tooltip("Count of forward (inbound) shortcuts (-1 = auto).")]
        public int f = -1;
        [Min(1)]
        [Tooltip("Maximum random attempts before giving up.")]
        public int tries = 60;
        [Min(1)]
        [Tooltip("Keep the best map out of this many valid candidates (higher = better Fun score, slower).")]
        public int pool = 4;

        [Header("5. Unity 3D Preview")]
        [Tooltip("Automatically generate and build the cave when Play starts.")]
        public bool generateOnStart = true;
        [Tooltip("Build merged 3D floor + cave wall meshes with a MeshCollider.")]
        public bool buildPreviewGeometry = true;
        [Min(0.25f)]
        [Tooltip("Size of each grid tile in Unity world units.")]
        public float tileSize = 2f;
        [Min(0.5f)]
        [Tooltip("Height of the carved cave walls in Unity world units.")]
        public float wallHeight = 3f;
        [Tooltip("Draw colored shortcut lines in the Scene view.")]
        public bool showGizmos = true;

        [Header("6. Player Spawn")]
        [Tooltip("Drag your Player GameObject here to teleport it to the Spawn chamber on generation.")]
        public Transform player;
        [Tooltip("Extra Y height above the floor when spawning the player.")]
        public float playerSpawnHeight = 1.5f;

        public Level LastLevel { get; private set; }
        public string LastFailure { get; private set; }

        private const string PreviewRootName = "GeneratedMap";

        private void Start()
        {
            if (generateOnStart) GenerateAndBuild();
        }

        [ContextMenu("Generate Map")]
        public void GenerateAndBuild()
        {
            var p = new Params
            {
                Seed = seed,
                Width = width,
                Height = height,
                Bands = bands,
                Corridor = corridor,
                PathsMin = pathsMin,
                PathsMax = pathsMax,
                ControlPoints = controlPoints,
                Sharpness = sharpness,
                Order = order,
                BreakChancePct = breakChancePct,
                Branches = branches,
                LoopBias = loopBias,
                Need = need,
                T1 = t1,
                T2 = t2,
                T3 = t3,
                F = f,
                Tries = tries,
                Pool = pool
            };

            if (!GenerateBest(p, out var level, out var fail))
            {
                LastLevel = null;
                LastFailure = fail;
                Debug.LogError("[MapGenFun] Map generation failed: " + fail, this);
                return;
            }

            LastLevel = level;
            LastFailure = "";
            Debug.Log("[MapGenFun] Hash=" + level.MapHashHex + " Fun=" + level.Fun.Overall + " Overlap=" + level.Fun.OverlapPct + "% Base=" + level.BaseLength + " ReturnAll=" + level.Report.ReturnAll, this);

            if (buildPreviewGeometry) BuildPreview(level);
            else ClearPreview();

            TeleportPlayerToSpawn();
        }

        [ContextMenu("Teleport Player To Spawn")]
        public void TeleportPlayerToSpawn()
        {
            if (player == null || LastLevel == null) return;

            Vector3 targetPos = transform.TransformPoint(LastLevel.ToUnityWorld(LastLevel.Spawn, tileSize, playerSpawnHeight));
            var cc = player.GetComponent<CharacterController>();
            bool reenableCc = false;
            if (cc != null && cc.enabled)
            {
                cc.enabled = false;
                reenableCc = true;
            }

            var rb = player.GetComponent<Rigidbody>();
            if (rb != null)
            {
                if (!rb.isKinematic)
                {
#if UNITY_6000_0_OR_NEWER
                    rb.linearVelocity = Vector3.zero;
#else
                    rb.velocity = Vector3.zero;
#endif
                    rb.angularVelocity = Vector3.zero;
                }
                rb.position = targetPos;
            }

            player.position = targetPos;
            Physics.SyncTransforms();

            if (reenableCc) cc.enabled = true;
        }

        [ContextMenu("Clear Preview")]
        public void ClearPreview()
        {
            Transform existing = transform.Find(PreviewRootName);
            if (existing == null) return;
            if (Application.isPlaying) Destroy(existing.gameObject);
            else DestroyImmediate(existing.gameObject);
        }

        private static Material MakeColorMaterial(Color color)
        {
            Shader shader = Shader.Find("Universal Render Pipeline/Lit");
            if (shader == null) shader = Shader.Find("Standard");
            if (shader == null) shader = Shader.Find("Diffuse");
            var mat = new Material(shader);
            mat.color = color;
            return mat;
        }

        private void BuildPreview(Level lv)
        {
            ClearPreview();

            var root = new GameObject(PreviewRootName);
            root.transform.SetParent(transform, false);

            var floorMat = MakeColorMaterial(new Color(0.52f, 0.57f, 0.64f));
            var wallTopMat = MakeColorMaterial(new Color(0.11f, 0.14f, 0.19f));
            var wallSideMat = MakeColorMaterial(new Color(0.28f, 0.34f, 0.43f));
            var spawnMat = MakeColorMaterial(new Color(0.08f, 0.72f, 0.65f));
            var goalMat = MakeColorMaterial(new Color(0.85f, 0.27f, 0.94f));
            var tierFMat = MakeColorMaterial(new Color(0.13f, 0.83f, 0.93f));
            var tier1Mat = MakeColorMaterial(new Color(0.20f, 0.83f, 0.60f));
            var tier2Mat = MakeColorMaterial(new Color(0.98f, 0.75f, 0.14f));
            var tier3Mat = MakeColorMaterial(new Color(0.91f, 0.47f, 0.98f));

            // Carved cave floor plane
            var floor = GameObject.CreatePrimitive(PrimitiveType.Cube);
            floor.name = "Floor";
            floor.transform.SetParent(root.transform, false);
            floor.transform.localPosition = new Vector3((lv.Width - 1) * tileSize * 0.5f, -0.25f, (lv.Height - 1) * tileSize * 0.5f);
            floor.transform.localScale = new Vector3(lv.Width * tileSize, 0.5f, lv.Height * tileSize);
            floor.GetComponent<Renderer>().sharedMaterial = floorMat;

            // Merged procedural meshes: dark bedrock top cap + lighter cliff side walls (with MeshCollider)
            // Replaces thousands of individual Cubes for huge speed and crisp top-down cave readability.
            var topVerts = new List<Vector3>();
            var topNorms = new List<Vector3>();
            var topTris = new List<int>();
            var sideVerts = new List<Vector3>();
            var sideNorms = new List<Vector3>();
            var sideTris = new List<int>();

            float half = tileSize * 0.5f;
            void AddQuad(List<Vector3> vs, List<Vector3> ns, List<int> ts, Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 n)
            {
                int i = vs.Count;
                vs.Add(a); vs.Add(b); vs.Add(c); vs.Add(d);
                ns.Add(n); ns.Add(n); ns.Add(n); ns.Add(n);
                ts.Add(i); ts.Add(i + 1); ts.Add(i + 2);
                ts.Add(i); ts.Add(i + 2); ts.Add(i + 3);
            }

            for (int y = 0; y < lv.Height; y++)
            {
                float cz = (lv.Height - 1 - y) * tileSize;
                float z0 = cz - half;
                float z1 = cz + half;
                for (int x = 0; x < lv.Width; x++)
                {
                    if (lv.IsAir(x, y)) continue;
                    float cx = x * tileSize;
                    float x0 = cx - half;
                    float x1 = cx + half;

                    AddQuad(topVerts, topNorms, topTris,
                        new Vector3(x0, wallHeight, z0),
                        new Vector3(x0, wallHeight, z1),
                        new Vector3(x1, wallHeight, z1),
                        new Vector3(x1, wallHeight, z0),
                        Vector3.up);

                    if (lv.IsAir(x + 1, y))
                        AddQuad(sideVerts, sideNorms, sideTris,
                            new Vector3(x1, 0f, z0),
                            new Vector3(x1, wallHeight, z0),
                            new Vector3(x1, wallHeight, z1),
                            new Vector3(x1, 0f, z1),
                            Vector3.right);
                    if (lv.IsAir(x - 1, y))
                        AddQuad(sideVerts, sideNorms, sideTris,
                            new Vector3(x0, 0f, z1),
                            new Vector3(x0, wallHeight, z1),
                            new Vector3(x0, wallHeight, z0),
                            new Vector3(x0, 0f, z0),
                            Vector3.left);
                    if (lv.IsAir(x, y - 1))
                        AddQuad(sideVerts, sideNorms, sideTris,
                            new Vector3(x1, 0f, z1),
                            new Vector3(x1, wallHeight, z1),
                            new Vector3(x0, wallHeight, z1),
                            new Vector3(x0, 0f, z1),
                            Vector3.forward);
                    if (lv.IsAir(x, y + 1))
                        AddQuad(sideVerts, sideNorms, sideTris,
                            new Vector3(x0, 0f, z0),
                            new Vector3(x0, wallHeight, z0),
                            new Vector3(x1, wallHeight, z0),
                            new Vector3(x1, 0f, z0),
                            Vector3.back);
                }
            }

            if (topVerts.Count > 0)
            {
                var topGo = new GameObject("CaveWalls_Top");
                topGo.transform.SetParent(root.transform, false);
                var topMesh = new Mesh { indexFormat = UnityEngine.Rendering.IndexFormat.UInt32 };
                topMesh.SetVertices(topVerts);
                topMesh.SetNormals(topNorms);
                topMesh.SetTriangles(topTris, 0);
                topMesh.RecalculateBounds();
                topGo.AddComponent<MeshFilter>().sharedMesh = topMesh;
                topGo.AddComponent<MeshRenderer>().sharedMaterial = wallTopMat;
            }

            if (sideVerts.Count > 0)
            {
                var sideGo = new GameObject("CaveWalls_Sides");
                sideGo.transform.SetParent(root.transform, false);
                var sideMesh = new Mesh { indexFormat = UnityEngine.Rendering.IndexFormat.UInt32 };
                sideMesh.SetVertices(sideVerts);
                sideMesh.SetNormals(sideNorms);
                sideMesh.SetTriangles(sideTris, 0);
                sideMesh.RecalculateBounds();
                sideGo.AddComponent<MeshFilter>().sharedMesh = sideMesh;
                sideGo.AddComponent<MeshRenderer>().sharedMaterial = wallSideMat;
                sideGo.AddComponent<MeshCollider>().sharedMesh = sideMesh;
            }

            // Spawn & Goal beacons
            var spawnObj = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            spawnObj.name = "Spawn";
            spawnObj.transform.SetParent(root.transform, false);
            spawnObj.transform.localPosition = lv.ToUnityWorld(lv.Spawn, tileSize, 0.75f);
            spawnObj.transform.localScale = new Vector3(tileSize * 0.9f, 0.75f, tileSize * 0.9f);
            spawnObj.GetComponent<Renderer>().sharedMaterial = spawnMat;

            var goalObj = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            goalObj.name = "Goal";
            goalObj.transform.SetParent(root.transform, false);
            goalObj.transform.localPosition = lv.ToUnityWorld(lv.Goal, tileSize, 0.75f);
            goalObj.transform.localScale = new Vector3(tileSize * 0.9f, 0.75f, tileSize * 0.9f);
            goalObj.GetComponent<Renderer>().sharedMaterial = goalMat;

            // Puzzle sockets
            var socketsRoot = new GameObject("Sockets");
            socketsRoot.transform.SetParent(root.transform, false);
            for (int i = 0; i < lv.Sockets.Count; i++)
            {
                Socket s = lv.Sockets[i];
                var orb = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                orb.name = "Socket_" + s.Id + "_Tier" + TierName(s.Tier) + (s.Required ? "_REQ" : "");
                orb.transform.SetParent(socketsRoot.transform, false);
                orb.transform.localPosition = lv.ToUnityWorld(s.Cell, tileSize, 1.0f);
                float sz = s.Required ? tileSize * 0.75f : tileSize * 0.55f;
                orb.transform.localScale = new Vector3(sz, sz, sz);
                Material mat = s.Tier == Tier.F ? tierFMat : s.Tier == Tier.T1 ? tier1Mat : s.Tier == Tier.T2 ? tier2Mat : tier3Mat;
                orb.GetComponent<Renderer>().sharedMaterial = mat;
            }
        }

        private void OnDrawGizmos()
        {
            if (!showGizmos || LastLevel == null) return;
            for (int i = 0; i < LastLevel.Edges.Count; i++)
            {
                ShortcutEdge e = LastLevel.Edges[i];
                Tier tier = LastLevel.Sockets[e.Socket].Tier;
                Gizmos.color = tier == Tier.F ? new Color(0.13f, 0.83f, 0.93f)
                             : tier == Tier.T1 ? new Color(0.20f, 0.83f, 0.60f)
                             : tier == Tier.T2 ? new Color(0.98f, 0.75f, 0.14f)
                             : new Color(0.91f, 0.47f, 0.98f);
                Vector3 a = transform.TransformPoint(LastLevel.ToUnityWorld(e.A, tileSize, 1.5f));
                Vector3 b = transform.TransformPoint(LastLevel.ToUnityWorld(e.B, tileSize, 1.5f));
                Gizmos.DrawLine(a, b);
            }
        }
#endif
    }
}
