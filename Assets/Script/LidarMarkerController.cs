using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;
#if SCREEN_TOOLS_GLTF
using GLTFast;
#endif

namespace LidarA1
{
    [Serializable]
    public sealed class MarkerSettings
    {
        public string type = "default", asset = "", color = "#ff5067",
            behavior = "follow", animation = "scale";
        public float size = 100, rotation = 0, opacity = 100, lifetime = 2;
    }

    // The existing tracker owns touch IDs and mapped coordinates; this class only renders.
    internal sealed class LidarMarkerController : IDisposable
    {
        const int PoolLimit = 128;
        const int ModelLayer = 30; // Reserve layer 30 for the off-screen thumbnail stage.
        readonly LidarMarkerAssets assets;
        readonly string settingsPath;
        MarkerSettings config = new MarkerSettings();
        readonly Dictionary<int, DisplayOverlay> overlays = new Dictionary<int, DisplayOverlay>();
        readonly List<LidarProjectionComposer.Visual> visuals = new List<LidarProjectionComposer.Visual>();
        readonly LidarProjectionComposer composer;
        internal bool ProjectionAvailable => composer.Available;
        internal bool ProjectionActive => composer.Active;
        internal string ProjectionMode => composer.Mode;
        internal int[] ProjectionDisplays => composer.Displays;
        internal LidarProjectionComposer.Tile[] ProjectionTiles => composer.Tiles;
        internal string ProjectionError => composer.Error;
        internal string ProjectionCompatibility(OutputLayout layout) => composer.Compatibility(layout);
        Texture2D ring, image;
        readonly List<Slot> pool = new List<Slot>();
        readonly Dictionary<int, Slot> live = new Dictionary<int, Slot>();
        readonly HashSet<int> seen = new HashSet<int>();
        readonly HashSet<int> current = new HashSet<int>();
        readonly List<int> remove = new List<int>();
        string assetKey = "", failure = "";
        float nextAssetCheck;
        bool disposed, hadVisible;
        int previewVersion;
        volatile string snapshot = "{}";
        volatile byte[] previewPng;
        Color tint = Color.white;

        sealed class Slot
        {
            internal int id;
            internal Vector2 point;
            internal float born, released = -1;
            internal bool active;
        }
        [Serializable] sealed class View
        {
            public MarkerSettings marker;
            public bool modelSupported, modelLoading, previewReady;
            public int previewVersion;
            public string error;
        }

#if SCREEN_TOOLS_GLTF
        GltfImport importer;
        GameObject stage;
        Camera modelCamera;
        RenderTexture modelTexture;
        bool modelLoading;
        int snapshotFrame = -1;
        int generation;
#endif
        static bool ModelSupported
        {
            get {
#if SCREEN_TOOLS_GLTF
                return true;
#else
                return false;
#endif
            }
        }
        internal LidarMarkerController(ProjectionManager projection = null)
        {
            composer = new LidarProjectionComposer(projection);
            string folder = Application.streamingAssetsPath;
#if UNITY_ANDROID && !UNITY_EDITOR
            folder = Application.persistentDataPath;
#endif
            assets = new LidarMarkerAssets(folder);
            settingsPath = Path.Combine(Application.persistentDataPath, "screen-tools-lidar-marker.json");
            try {
                if (File.Exists(settingsPath)) {
                    var loaded = new MarkerSettings();
                    JsonUtility.FromJsonOverwrite(File.ReadAllText(settingsPath), loaded);
                    Validate(loaded, false); config = loaded;
                }
            } catch (Exception e) { failure = e.Message; }
            Publish();
        }

        static bool InRange(float n, float min, float max) => !float.IsNaN(n) && !float.IsInfinity(n) && n >= min && n <= max;
        void Validate(MarkerSettings c, bool requireFile)
        {
            if (c == null || (c.type != "default" && c.type != "image" && c.type != "model") ||
                (c.behavior != "follow" && c.behavior != "spawn" && c.behavior != "hold") ||
                (c.animation != "none" && c.animation != "scale" && c.animation != "fade" &&
                 c.animation != "rotate" && c.animation != "bounce") ||
                !InRange(c.size, 10, 250) || !InRange(c.rotation, 0, 360) ||
                !InRange(c.opacity, 0, 100) || !InRange(c.lifetime, .1f, 60) ||
                string.IsNullOrEmpty(c.color) || c.color.Length != 7 || c.color[0] != '#' ||
                !ColorUtility.TryParseHtmlString(c.color, out _)) throw new IOException("Invalid marker settings");
            if (c.type != "default") {
                assets.Resolve(c.type, c.asset);
                if (requireFile) {
                    if (c.type == "model" && !ModelSupported) throw new IOException("Install glTFast and enable SCREEN_TOOLS_GLTF");
                    assets.CheckExists(c.type, c.asset);
                }
            } else c.asset = "";
        }
        void Persist(MarkerSettings c)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(settingsPath));
            string tmp = settingsPath + ".tmp";
            try {
                File.WriteAllText(tmp, JsonUtility.ToJson(c, true));
                if (File.Exists(settingsPath)) File.Replace(tmp, settingsPath, null);
                else File.Move(tmp, settingsPath);
            } finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }
        internal void Apply(MarkerSettings c)
        {
            Validate(c, true);
            bool changedAsset = config.type != c.type || config.asset != c.asset;
            bool changedMode = config.behavior != c.behavior;
            Persist(c);
            config = c;
            if (changedMode || changedAsset) ClearSlots();
            if (changedAsset) { assetKey = ""; nextAssetCheck = 0; ReleaseAsset(); failure = ""; }
            Publish();
        }
        internal void DeleteModel(string name)
        {
            assets.Delete(name);
            if (config.type == "model" && string.Equals(config.asset, name, StringComparison.OrdinalIgnoreCase)) {
                var fallback = JsonUtility.FromJson<MarkerSettings>(JsonUtility.ToJson(config));
                fallback.type = "default"; fallback.asset = "";
                Apply(fallback);
            }
        }
        void Publish()
        {
            snapshot = JsonUtility.ToJson(new View {
                marker = config, modelSupported = ModelSupported,
#if SCREEN_TOOLS_GLTF
                modelLoading = modelLoading,
#endif
                previewVersion = previewVersion, previewReady = previewPng != null, error = failure
            });
        }
        internal bool Handle(HttpListenerContext c, string path, string method) =>
            assets.Handle(c, path, method, snapshot, previewPng);

        // Pooled UI images per actual display. A logical marker is created only
        // once; compatible displays receive the required visible instances.
        sealed class DisplayOverlay
        {
            internal readonly Canvas canvas;
            internal readonly CanvasScaler scaler;
            internal readonly RectTransform root;
            internal readonly List<RawImage> images = new List<RawImage>();
            internal int used;
            internal DisplayOverlay(int display)
            {
                var go = new GameObject("LiDAR Touch Overlay " + (display + 1),
                    typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
                canvas = go.GetComponent<Canvas>(); canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.targetDisplay = display; canvas.sortingOrder = 1000; canvas.enabled = false;
                scaler = go.GetComponent<CanvasScaler>();
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                root = go.GetComponent<RectTransform>();
            }
            internal void Draw(LidarProjectionComposer.Visual v, Vector2 local, Vector2 tileSize)
            {
                RawImage img;
                if (used < images.Count) img = images[used];
                else {
                    var go = new GameObject("LiDAR marker", typeof(RectTransform), typeof(RawImage));
                    go.transform.SetParent(root, false);
                    img = go.GetComponent<RawImage>(); img.raycastTarget = false;
                    images.Add(img);
                }
                used++;
                var rt = img.rectTransform;
                rt.anchorMin = rt.anchorMax = new Vector2(local.x / Mathf.Max(1, tileSize.x), 1 - local.y / Mathf.Max(1, tileSize.y));
                rt.anchoredPosition = Vector2.zero;
                rt.sizeDelta = v.size; rt.localScale = Vector3.one;
                rt.localRotation = Quaternion.Euler(0, 0, -v.angle);
                img.texture = v.texture; img.color = v.color;
                if (!img.gameObject.activeSelf) img.gameObject.SetActive(true);
            }
            internal void Finish()
            {
                for (int i = used; i < images.Count; i++)
                    if (images[i].gameObject.activeSelf) images[i].gameObject.SetActive(false);
                canvas.enabled = used != 0;
            }
        }
        void EnsureRing()
        {
            if (ring != null) return;
            ring = new Texture2D(64, 64, TextureFormat.RGBA32, false);
            var pixels = new Color32[64 * 64];
            for (int y = 0; y < 64; y++) for (int x = 0; x < 64; x++) {
                var d = Mathf.Sqrt((x - 31.5f) * (x - 31.5f) + (y - 31.5f) * (y - 31.5f));
                byte alpha = (byte)(Mathf.Clamp01(Mathf.Max(1 - Mathf.Abs(d - 25) / 2.8f, 1 - d / 5)) * 255);
                pixels[y * 64 + x] = new Color32(255, 255, 255, alpha);
            }
            ring.SetPixels32(pixels); ring.Apply();
        }
        void Hide(Slot slot)
        {
            slot.active = false;
            if (live.TryGetValue(slot.id, out var linked) && linked == slot) live.Remove(slot.id);
        }
        internal void ClearSlots()
        {
            foreach (var slot in pool) Hide(slot);
            live.Clear(); seen.Clear(); current.Clear();
            foreach (var o in overlays.Values) { o.used = 0; o.Finish(); }
            visuals.Clear(); composer.Restore();
        }
        Slot Acquire(int id, Vector2 point, float now)
        {
            Slot slot = pool.Find(p => !p.active);
            if (slot == null && pool.Count >= PoolLimit) {
                // Prefer evicting detached spawn effects, then oldest slot.
                foreach (var p in pool)
                    if (slot == null || p.born < slot.born) slot = p;
                Hide(slot);
            }
            if (slot == null) { slot = new Slot(); pool.Add(slot); }
            slot.id = id; slot.point = point; slot.born = now; slot.released = -1;
            slot.active = true;
            live[id] = slot;
            return slot;
        }
        void ReleaseAsset()
        {
            // Unlink existing UI before releasing imported textures.
            foreach (var o in overlays.Values) foreach (var img in o.images) if (img != null) img.texture = ring;
            if (image != null) { Object.Destroy(image); image = null; }
            previewPng = null;
#if SCREEN_TOOLS_GLTF
            generation++;
            snapshotFrame = -1;
            if (stage != null) { stage.SetActive(false); Object.Destroy(stage); stage = null; }
            if (modelTexture != null) { modelTexture.Release(); Object.Destroy(modelTexture); modelTexture = null; }
            modelCamera = null;
            if (importer != null) { importer.Dispose(); importer = null; }
#endif
        }

        void RefreshAsset(float now)
        {
            if (now < nextAssetCheck) return;
            nextAssetCheck = now + .8f;
            if (config.type == "default") { if (assetKey != "default") { ReleaseAsset(); assetKey = "default"; failure = ""; Publish(); } return; }
            string key;
            try {
                assets.CheckExists(config.type, config.asset);
                var info = new FileInfo(assets.Resolve(config.type, config.asset));
                key = config.type + ":" + config.asset + ":" + info.LastWriteTimeUtc.Ticks + ":" + info.Length;
            } catch (Exception e) {
                if (assetKey != "missing" || failure != e.Message) { ReleaseAsset(); assetKey = "missing"; failure = e.Message; Publish(); }
                return;
            }
            if (key == assetKey) return;
#if SCREEN_TOOLS_GLTF
            if (modelLoading) return; // finish or discard in-flight import first
#endif
            ReleaseAsset(); assetKey = key; failure = "";
            try {
                if (config.type == "image") {
                    var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                    try {
                        if (!texture.LoadImage(assets.Read("image", config.asset)) || texture.width > 4096 || texture.height > 4096)
                            throw new IOException("Invalid image or exceeds 4096 px");
                        image = texture; texture = null;
                    } finally { if (texture != null) Object.Destroy(texture); }
                } else {
#if SCREEN_TOOLS_GLTF
                    LoadModel(assets.Read("model", config.asset), assets.Resolve("model", config.asset), generation);
#else
                    failure = "Install glTFast and enable SCREEN_TOOLS_GLTF";
#endif
                }
            } catch (Exception e) { failure = e.Message; }
            Publish();
        }

#if SCREEN_TOOLS_GLTF
        async void LoadModel(byte[] bytes, string filePath, int ticket)
        {
            modelLoading = true;
            GltfImport localImporter = null;
            GameObject localStage = null;
            RenderTexture localTexture = null;
            try {
                localImporter = new GltfImport();
                if (!await localImporter.Load(bytes, new Uri(filePath))) throw new IOException("Could not load GLB");
                if (disposed || ticket != generation) return;
                localStage = new GameObject("LiDAR GLB render stage");
                localStage.transform.position = new Vector3(50000, 50000, 50000);
                var content = new GameObject("Model");
                content.transform.SetParent(localStage.transform, false);
                // Import before activating the stage camera.
                if (!await localImporter.InstantiateMainSceneAsync(content.transform))
                    throw new IOException("Could not instantiate GLB");
                if (disposed || ticket != generation) return;
                foreach (var t in content.GetComponentsInChildren<Transform>(true)) t.gameObject.layer = ModelLayer;
                foreach (var camera in content.GetComponentsInChildren<Camera>(true)) camera.enabled = false;
                foreach (var light in content.GetComponentsInChildren<Light>(true)) light.enabled = false;
                var renderers = content.GetComponentsInChildren<Renderer>(true);
                if (renderers.Length == 0) throw new IOException("Model has no renderable geometry");
                var bounds = renderers[0].bounds;
                foreach (var renderer in renderers) bounds.Encapsulate(renderer.bounds);
                float diameter = bounds.size.magnitude;
                if (!InRange(diameter, .000001f, 1000000f)) throw new IOException("Invalid model bounds");
                content.transform.localScale = Vector3.one * (2f / diameter);
                var centerOffset = bounds.center - localStage.transform.position;
                content.transform.localPosition = -centerOffset * (2f / diameter);
                // One real 3D render is shared across the touch UI pool.
                localTexture = new RenderTexture(512, 512, 24, RenderTextureFormat.ARGB32);
                localTexture.Create();
                var cameraObject = new GameObject("Marker model camera", typeof(Camera));
                cameraObject.transform.SetParent(localStage.transform, false);
                cameraObject.transform.localPosition = new Vector3(2.5f, 1.65f, -3.5f);
                cameraObject.transform.LookAt(localStage.transform.position);
                var cam = cameraObject.GetComponent<Camera>();
                cam.targetTexture = localTexture; cam.cullingMask = 1 << ModelLayer;
                cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.clear;
                cam.orthographic = true; cam.orthographicSize = 1.25f;
                cam.nearClipPlane = .1f; cam.farClipPlane = 12;
                cam.allowHDR = false; cam.allowMSAA = false;
                var lightObject = new GameObject("Marker model light", typeof(Light));
                lightObject.transform.SetParent(localStage.transform, false);
                lightObject.transform.localPosition = new Vector3(2f, 3f, -3f);
                var sun = lightObject.GetComponent<Light>(); sun.type = LightType.Point;
                sun.range = 9f; sun.intensity = 3f; sun.cullingMask = 1 << ModelLayer; sun.shadows = LightShadows.None;
                foreach (var animation in content.GetComponentsInChildren<Animation>(true))
                    if (animation.clip != null) animation.Play();
                importer = localImporter; localImporter = null;
                stage = localStage; localStage = null;
                modelTexture = localTexture; localTexture = null; modelCamera = cam;
                snapshotFrame = Time.frameCount + 3;
            } catch (Exception e) {
                if (!disposed && ticket == generation) failure = e.Message;
            } finally {
                if (localStage != null) { localStage.SetActive(false); Object.Destroy(localStage); }
                if (localTexture != null) { localTexture.Release(); Object.Destroy(localTexture); }
                localImporter?.Dispose();
                modelLoading = false;
                if (!disposed) Publish();
            }
        }
        void CapturePreview()
        {
            if (snapshotFrame < 0 || Time.frameCount < snapshotFrame || modelTexture == null) return;
            snapshotFrame = -1;
            var old = RenderTexture.active;
            Texture2D bitmap = null;
            try {
                RenderTexture.active = modelTexture;
                bitmap = new Texture2D(modelTexture.width, modelTexture.height, TextureFormat.RGBA32, false);
                bitmap.ReadPixels(new Rect(0, 0, bitmap.width, bitmap.height), 0, 0);
                bitmap.Apply(); previewPng = bitmap.EncodeToPNG(); previewVersion++;
            } catch (Exception e) { failure = e.Message; }
            finally { RenderTexture.active = old; if (bitmap != null) Object.Destroy(bitmap); }
            Publish();
        }
#endif
        Texture ActiveTexture()
        {
            if (config.type == "image" && image != null) return image;
#if SCREEN_TOOLS_GLTF
            if (config.type == "model" && modelTexture != null) return modelTexture;
#endif
            return ring;
        }

        internal void Tick(IReadOnlyList<Contact> touches, Settings settings, LidarOutputRouter router, bool show)
        {
            if (disposed) return;
            float now = Time.unscaledTime;
            EnsureRing();
            RefreshAsset(now);
#if SCREEN_TOOLS_GLTF
            CapturePreview();
#endif
            if (!show) {
                if (hadVisible) ClearSlots();
                // Disabled means no lingering/replayed spawn effects on re-enable.
                seen.Clear(); foreach (var t in touches) seen.Add(t.id);
                hadVisible = false;
                visuals.Clear(); composer.Render(router.Layout, router.Size(settings), visuals);
#if SCREEN_TOOLS_GLTF
                if (modelCamera != null && snapshotFrame < 0) modelCamera.enabled = false;
#endif
                return;
            }
            hadVisible = true;
            Vector2 tileSize = new Vector2(settings.outputWidth, settings.outputHeight);
            visuals.Clear();
            foreach (var o in overlays.Values) o.used = 0;
            current.Clear();
            foreach (var t in touches) {
                current.Add(t.id);
                if (seen.Add(t.id) || (config.behavior != "spawn" && !live.ContainsKey(t.id))) Acquire(t.id, t.pixel, now);
                if (config.behavior == "follow" && live.TryGetValue(t.id, out var slot)) slot.point = t.pixel;
            }
            remove.Clear();
            foreach (var id in seen) if (!current.Contains(id)) remove.Add(id);
            foreach (var id in remove) seen.Remove(id);
            var texture = ActiveTexture();
            if (!ColorUtility.TryParseHtmlString(config.color, out tint)) tint = Color.white;
            bool visible = false;
            foreach (var slot in pool) {
                if (!slot.active) continue;
                float age = Mathf.Max(0, now - slot.born);
                bool spawn = config.behavior == "spawn";
                if (spawn && age >= config.lifetime) { Hide(slot); continue; }
                if (!spawn && !current.Contains(slot.id) && slot.released < 0) slot.released = now;
                float exit = spawn ? Mathf.Clamp01((config.lifetime - age) / .2f) :
                    slot.released < 0 ? 1 : Mathf.Clamp01(1 - (now - slot.released) / .2f);
                if (!spawn && exit <= 0) { Hide(slot); continue; }
                float scale = 1, alpha = config.opacity / 100f, angle = config.rotation, bounce = 0;
                float t = Mathf.Clamp01(age / .22f);
                if (config.animation == "scale") scale = Mathf.Lerp(.15f, 1, 1 - (1-t)*(1-t)) * exit;
                else if (config.animation == "fade") alpha *= t * exit;
                else if (config.animation == "rotate") angle += age * 90;
                else if (config.animation == "bounce") bounce = Mathf.Abs(Mathf.Sin(age * 6)) * Mathf.Exp(-age * .7f) * 16;
                float pixels = 48 * config.size / 100f;
                float aspect = (float)texture.width / Mathf.Max(1, texture.height);
                var color = texture == ring ? tint : Color.white;
                color.a = alpha;
                var size = (aspect >= 1 ? new Vector2(pixels, pixels / aspect) : new Vector2(pixels * aspect, pixels)) * scale;
                var visual = new LidarProjectionComposer.Visual {
                    point = slot.point - new Vector2(0, bounce), size = size,
                    angle = angle, texture = texture, color = color
                };
                visuals.Add(visual);
                visible = true;
            }
            bool projected = composer.Render(router.Layout, router.Size(settings), visuals);
            if (!projected)
            {
                for (int i=0; i<router.Count; i++)
                {
                    int display = router.Layout.displays[i];
                    if (display < 0 || display >= Display.displays.Length) continue;
                    if (display > 0 && !Display.displays[display].active) {
                        try { Display.displays[display].Activate(); } catch (Exception e) { Debug.LogWarning(e.Message); continue; }
                    }
                    foreach (var visual in visuals)
                    {
                        // The circle radius covers the rotated bounding box too.
                        if (!router.LocalPosition(visual.point, i, tileSize, visual.size.magnitude*.5f, out var local)) continue;
                        if (!overlays.TryGetValue(display, out var overlay)) {
                            overlay = new DisplayOverlay(display); overlays.Add(display, overlay);
                        }
                        overlay.scaler.referenceResolution = tileSize;
                        overlay.Draw(visual, local, tileSize);
                    }
                }
            }
            foreach (var o in overlays.Values) o.Finish();
#if SCREEN_TOOLS_GLTF
            if (modelCamera != null) modelCamera.enabled = visible || snapshotFrame >= 0;
#endif
        }
        public void Dispose()
        {
            disposed = true;
            ClearSlots(); ReleaseAsset();
            composer.Dispose();
            foreach (var o in overlays.Values) if (o.canvas != null) Object.Destroy(o.canvas.gameObject);
            overlays.Clear();
            if (ring != null) Object.Destroy(ring);
        }
    }
}
