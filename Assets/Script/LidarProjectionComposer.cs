using System;
using System.Collections.Generic;
using UnityEngine;
using Object = UnityEngine.Object;

namespace LidarA1
{
    // Keep the media RenderTexture untouched. The temporary composited copy is
    // sampled by the existing ProjectionManager materials (crop, warp, blend).
    public sealed class LidarProjectionComposer : IDisposable
    {
        internal struct Visual
        {
            internal Vector2 point, size;
            internal float angle;
            internal Color color;
            internal Texture texture;
        }
        readonly ProjectionManager projection;
        readonly Dictionary<Material, Texture> originals = new Dictionary<Material,Texture>();
        RenderTexture composite;
        Material paint;
        internal string Error { get; private set; } = "";
        internal bool Active { get; private set; }
        internal bool Available => projection != null && projection.sourceTexture != null;
        internal LidarProjectionComposer(ProjectionManager projection) { this.projection = projection; }
        internal string Mode => projection != null && projection.config != null ? projection.config.mode : "";
        internal int[] Displays
        {
            get {
                if (projection == null || projection.config == null || projection.config.outputs == null) return Array.Empty<int>();
                var cfg = projection.config;
                int count = Mathf.Clamp(cfg.count, 0, cfg.outputs.Length);
                var ids = new int[count];
                for (int i = 0; i < count; i++) ids[i] = cfg.outputs[i] == null ? -1 : cfg.outputs[i].display;
                return ids;
            }
        }

        [Serializable] public sealed class Tile
        {
            public int display;
            public float x, w;
            public bool flipX, flipY;
        }
        internal Tile[] Tiles
        {
            get {
                if (projection == null || projection.config == null || projection.config.outputs == null)
                    return Array.Empty<Tile>();
                var c = projection.config;
                int n = Mathf.Clamp(c.count, 0, c.outputs.Length);
                if (n == 0 || (c.mode != "split" && c.mode != "mirror")) return Array.Empty<Tile>();
                float overlap = c.mode == "split" && n > 1 ? c.overlap : 0;
                float w = c.mode == "mirror" ? 1 : (1 + overlap * (n - 1)) / n;
                var tiles = new Tile[n];
                for (int i=0;i<n;i++) {
                    var o = c.outputs[i];
                    if (o == null) return Array.Empty<Tile>();
                    tiles[i] = new Tile { display=o.display, x=c.mode=="mirror"?0:i*(w-overlap), w=w,
                        flipX=o.flipX, flipY=o.flipY };
                }
                return tiles;
            }
        }
        internal string Compatibility(OutputLayout layout)
        {
            if (!Available) return "ProjectionManager not connected";
            var c = projection.config;
            if (c == null || c.simulation) return "Warp & Blend requires physical projection outputs";
            if ((layout.mode == "extended" && c.mode != "split") ||
                (layout.mode == "duplicate" && c.mode != "mirror") || layout.mode == "independent")
                return "Match Projection mode: Horizontal Split for Extended, Duplicate Video for Duplicate";
            var displays = Displays;
            if (displays.Length != layout.displays.Length) return "Select all configured projector displays in projection order";
            for (int i=0;i<displays.Length;i++) {
                if (displays[i] != layout.displays[i]) return "Select all configured projector displays in projection order";
                var warp = projection.GetWarp(i);
                var renderer = warp != null ? warp.GetComponent<MeshRenderer>() : null;
                if (renderer == null || renderer.sharedMaterial == null) return "Projection output not initialized";
                if (renderer.sharedMaterial.mainTexture != projection.sourceTexture &&
                    renderer.sharedMaterial.mainTexture != composite)
                    return "Projector uses a different source texture";
            }
            return "";
        }
        internal void Restore()
        {
            foreach (var p in originals) if (p.Key != null && p.Key.mainTexture == composite) p.Key.mainTexture = p.Value;
            originals.Clear(); Active = false;
        }
        void EnsureTexture(RenderTexture source)
        {
            if (composite != null && composite.width == source.width && composite.height == source.height && composite.IsCreated()) return;
            Restore();
            if (composite != null) { composite.Release(); Object.Destroy(composite); }
            composite = new RenderTexture(source.width, source.height, 0, RenderTextureFormat.ARGB32);
            composite.name = "LiDAR projected markers";
            composite.filterMode = FilterMode.Bilinear; composite.wrapMode = TextureWrapMode.Clamp;
            if (!composite.Create()) throw new InvalidOperationException("Could not create marker composite");
        }
        internal bool Render(OutputLayout layout, Vector2 logicalSize, List<Visual> visuals)
        {
            if (!layout.throughProjection) { Error = ""; Restore(); return false; }
            Error = Compatibility(layout);
            if (Error.Length != 0) { Restore(); return false; }
            if (visuals.Count == 0) { Restore(); return true; }
            try {
                if (paint == null) {
                    var shader = Resources.Load<Shader>("LidarMarkerComposite");
                    if (shader == null || !shader.isSupported) throw new InvalidOperationException("Missing or unsupported Resources/LidarMarkerComposite.shader");
                    paint = new Material(shader);
                }
                var source = projection.sourceTexture;
                EnsureTexture(source);
                var previous = RenderTexture.active;
                try {
                    Graphics.Blit(source, composite);
                    RenderTexture.active = composite;
                    GL.PushMatrix();
                    try {
                        GL.LoadPixelMatrix(0, composite.width, composite.height, 0);
                        float sx = composite.width / Mathf.Max(1, logicalSize.x), sy = composite.height / Mathf.Max(1, logicalSize.y);
                        foreach (var v in visuals) {
                            if (v.texture == null || v.color.a <= 0 || v.size.x <= 0 || v.size.y <= 0) continue;
                            paint.SetTexture("_MainTex", v.texture);
                            if (!paint.SetPass(0)) continue;
                            GL.Begin(GL.QUADS);
                            GL.Color(v.color);
                            float a = v.angle * Mathf.Deg2Rad, cs = Mathf.Cos(a), sn = Mathf.Sin(a);
                            Vertex(v, -.5f, -.5f, 0, 1, cs, sn, sx, sy);
                            Vertex(v, .5f, -.5f, 1, 1, cs, sn, sx, sy);
                            Vertex(v, .5f, .5f, 1, 0, cs, sn, sx, sy);
                            Vertex(v, -.5f, .5f, 0, 0, cs, sn, sx, sy);
                            GL.End();
                        }
                    } finally { GL.PopMatrix(); }
                } finally { RenderTexture.active = previous; }
                for (int i=0;i<layout.displays.Length;i++) {
                    var m = projection.GetWarp(i).GetComponent<MeshRenderer>().sharedMaterial;
                    if (!originals.ContainsKey(m)) originals.Add(m, m.mainTexture);
                    m.mainTexture = composite;
                }
                Active = true; Error = ""; return true;
            } catch(Exception e) { Error = e.Message; Restore(); return false; }
        }
        static void Vertex(Visual v,float x,float y,float u,float w,float cs,float sn,float sx,float sy)
        {
            float xx = x * v.size.x, yy = y * v.size.y;
            GL.TexCoord2(u,w);
            GL.Vertex3((v.point.x + xx*cs - yy*sn)*sx, (v.point.y + xx*sn + yy*cs)*sy, 0);
        }
        public void Dispose()
        {
            Restore();
            if (composite != null) { composite.Release(); Object.Destroy(composite); }
            if (paint != null) Object.Destroy(paint);
        }
    }
}
