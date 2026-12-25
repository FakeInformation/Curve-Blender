using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace LidarA1
{
    [Serializable] public sealed class OutputRegion
    {
        public int display;
        public Vector2[] corners = Array.Empty<Vector2>();
    }
    [Serializable] public sealed class OutputLayout
    {
        public string mode = "extended";
        public int[] displays = new[] { 0 };
        public bool throughProjection;
        public OutputRegion[] regions = Array.Empty<OutputRegion>();
    }

    // Coordinates use the configured per-display reference size. Extended and
    // independent use one horizontal logical atlas; duplicate uses a single tile.
    internal sealed class LidarOutputRouter
    {
        internal const int MaxDisplays = 8;
        internal readonly OutputLayout Layout;
        readonly Homography[] regions;
        internal int Count => Layout.displays.Length;
        internal bool Independent => Layout.mode == "independent";
        internal bool Duplicate => Layout.mode == "duplicate";
        internal int TileCount => Duplicate ? 1 : Count;
        internal int Width(Settings s) => s.outputWidth * TileCount;
        internal Vector2 Size(Settings s) => new Vector2(Width(s), s.outputHeight);

        internal LidarOutputRouter(OutputLayout layout, int available)
        {
            if (layout == null || (layout.mode != "extended" && layout.mode != "duplicate" && layout.mode != "independent") ||
                layout.displays == null || layout.displays.Length < 1 || layout.displays.Length > MaxDisplays ||
                layout.regions == null || layout.regions.Length > MaxDisplays)
                throw new IOException("Invalid output layout");
            if (layout.mode == "independent" && layout.throughProjection)
                throw new IOException("Independent ROI uses direct display output");
            var ids = new HashSet<int>();
            foreach (int display in layout.displays)
                if (display < 0 || display >= available || !ids.Add(display))
                    throw new IOException("Select distinct available displays");
            var regionIds = new HashSet<int>();
            foreach (var r in layout.regions)
            {
                if (r == null || r.display < 0 || r.display >= MaxDisplays ||
                    !regionIds.Add(r.display) || r.corners == null ||
                    (r.corners.Length != 0 && r.corners.Length != 4))
                    throw new IOException("Invalid display region");
                if (r.corners.Length == 4 && !Homography.TryCreate(r.corners, out _))
                    throw new IOException("Invalid region calibration (TL, TR, BR, BL)");
                foreach (var p in r.corners)
                    if (Mathf.Abs(p.x) > 100000 || Mathf.Abs(p.y) > 100000)
                        throw new IOException("Region coordinates exceed limit");
            }
            Layout = layout;
            regions = new Homography[Count];
            for (int i = 0; i < Count; i++)
            {
                var reg = Array.Find(layout.regions, r => r.display == layout.displays[i]);
                if (reg != null && reg.corners.Length == 4) Homography.TryCreate(reg.corners, out regions[i]);
            }
        }
        // A previously saved layout may reference unplugged displays. Fall back
        // to remaining real displays without discarding the sensor configuration.
        internal static OutputLayout Recover(OutputLayout l, int legacy, int available)
        {
            available = Math.Max(1, Math.Min(MaxDisplays, available));
            if (l == null) l = new OutputLayout { displays = new[] { Mathf.Clamp(legacy, 0, available - 1) } };
            var valid = new List<int>();
            foreach (var d in l.displays ?? Array.Empty<int>())
                if (d >= 0 && d < available && !valid.Contains(d)) valid.Add(d);
            if (valid.Count == 0) valid.Add(Mathf.Clamp(legacy, 0, available - 1));
            l.displays = valid.ToArray();
            l.regions = l.regions ?? Array.Empty<OutputRegion>();
            if (l.mode == "independent") l.throughProjection = false;
            return l;
        }
        static bool Unit(Vector2 p) => !float.IsNaN(p.x) && !float.IsNaN(p.y) &&
            p.x >= -.01f && p.x <= 1920.01f && p.y >= -.01f && p.y <= 1080.01f;
        internal bool TryMapIndependent(Settings s, Vector2 mm, out Vector2 pixel)
        {
            pixel = default;
            for (int i = 0; i < Count; i++)
            {
                if (regions[i] == null || !regions[i].Map(mm, out var p) || !Unit(p)) continue;
                // If calibrated polygons overlap, the first selected display wins.
                float u = Mathf.Clamp01(p.x / 1920f), v = Mathf.Clamp01(p.y / 1080f);
                if (s.flipOutputX) u = 1 - u;
                if (s.flipOutputY) v = 1 - v;
                // Retain the region identity at the exact right boundary of a tile.
                pixel = new Vector2(i * s.outputWidth + Mathf.Min(u * s.outputWidth, s.outputWidth - .01f), v * s.outputHeight);
                return true;
            }
            return false;
        }
        internal bool TryMap(Settings s, Homography h, Vector2 mm, out Vector2 pixel)
        {
            if (Independent) return TryMapIndependent(s, mm, out pixel);
            pixel = default;
            if (!s.Contains(mm)) return false;
            Vector2 p;
            if (s.useHomography && h != null) { if (!h.Map(mm, out p)) return false; }
            else p = s.AutoMap(mm);
            if (!Unit(p)) return false;
            float u = Mathf.Clamp01(p.x / 1920f), v = Mathf.Clamp01(p.y / 1080f);
            if (s.flipOutputX) u = 1 - u;
            if (s.flipOutputY) v = 1 - v;
            pixel = new Vector2(u * Width(s), v * s.outputHeight);
            return true;
        }

        internal int TileFor(float x, float width) =>
            Duplicate ? 0 : Mathf.Clamp(Mathf.FloorToInt(x / Mathf.Max(1, width)), 0, Count - 1);

        // Geometry for direct overlays; the extended marker can straddle a seam.
        internal bool LocalPosition(Vector2 point, int tile, Vector2 tileSize, float radius, out Vector2 local)
        {
            local = new Vector2(point.x - (Duplicate ? 0 : tile * tileSize.x), point.y);
            if (Independent && TileFor(point.x, tileSize.x) != tile) return false;
            if (Duplicate || Independent) return true;
            return local.x >= -radius && local.x <= tileSize.x + radius;
        }
    }
}
