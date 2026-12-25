using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using UnityEngine;
using UnityEngine.UI;

namespace LidarA1
{
    // Owned by UnityHttpServer. All Unity operations run on the main thread.
    public sealed class LidarWebController : IDisposable
    {
        [Serializable] public sealed class Command
        {
            public string action, port, name;
            public MarkerSettings marker;
            public OutputLayout layout;
            public Settings settings;
            public Vector2[] corners;
            public bool enabled;
            public int display;
            public float x, y;
        }
        [Serializable] public sealed class Result
        {
            public bool done, ok;
            public string id, message;
        }
        [Serializable] public sealed class State
        {
            public Settings settings;
            public OutputLayout layout;
            public int logicalWidth, logicalHeight;
            public bool projectionAvailable, projectionActive;
            public string projectionMode, projectionError;
            public int[] projectionDisplays;
            public LidarProjectionComposer.Tile[] projectionTiles;
            public string status, error;
            public string[] ports;
            public bool supported, running, hasFrames, showMarkers, testing;
            public int display, displayCount, captureRemaining, rawCount, foregroundCount, acceptedCount;
            public float scanHz;
            public Vector2[] raw, foreground, roi;
            public ClusterInfo[] clusters;
            public Contact[] touches;
        }
        [Serializable] sealed class Config
        {
            public Settings settings = new Settings();
            public bool showMarkers = true;
            public int display;
            public OutputLayout outputLayout;
        }
        sealed class Job { public string id, json; }
        readonly RPLidarSerial serial = new RPLidarSerial();
        readonly Detector detector = new Detector();
        readonly Tracker tracker = new Tracker();
        readonly List<Vector2> mapped = new List<Vector2>();
        readonly ConcurrentQueue<Job> jobs = new ConcurrentQueue<Job>();
        readonly ConcurrentDictionary<string,string> results = new ConcurrentDictionary<string,string>();
        readonly Queue<string> completed = new Queue<string>();
        readonly object queueGate = new object();
        readonly string configPath;
        Config config = new Config();
        Homography calibration;
        LidarOutputRouter router;
        static int AvailableDisplays => Math.Max(1, Math.Min(LidarOutputRouter.MaxDisplays, Display.displays.Length));
        string[] ports = Array.Empty<string>();
        int sequence, pending;
        bool acceptScans, hasFrames, capturingWasActive, disposed;
        float lastScan = -100, scanHz, nextPublish, testingUntil;
        string error = "";
        volatile string stateJson = "{}";
        public string StateJson => stateJson;
        public IReadOnlyList<Contact> ActiveTouches => tracker.Active;
        public event Action<Contact> TouchDown, TouchMove, TouchUp;
        public Vector2 OutputSize => router.Size(config.settings);
        public bool IsTesting => testingUntil > 0;

        readonly LidarMarkerController marker;
        public bool TryHandleMarkerRequest(HttpListenerContext c, string path, string method) =>
            marker.Handle(c, path, method);

        public LidarWebController(ProjectionManager projection = null)
        {
            configPath = Path.Combine(Application.persistentDataPath, "screen-tools-lidar.json");
            tracker.Down += c => TouchDown?.Invoke(c);
            tracker.Move += c => TouchMove?.Invoke(c);
            tracker.Up += c => TouchUp?.Invoke(c);
            marker = new LidarMarkerController(projection);
            config.outputLayout = new OutputLayout();
            router = new LidarOutputRouter(config.outputLayout, AvailableDisplays);
            Load();
            RefreshPorts();
            Publish();
        }

        static bool WindowsSupported
        {
            get
            {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                return true;
#else
                return false;
#endif
            }
        }
        public bool TryEnqueue(string json, out string id)
        {
            lock (queueGate)
            {
                id = null;
                if (disposed || pending >= 16) return false;
                id = Guid.NewGuid().ToString("N");
                jobs.Enqueue(new Job { id = id, json = json });
                pending++;
                return true;
            }
        }
        public bool TryResult(string id, out string json)
        {
            json = null;
            return id != null && results.TryGetValue(id, out json);
        }
        void Complete(Job job, bool ok, string message)
        {
            results[job.id] = JsonUtility.ToJson(new Result { done = true, ok = ok, id = job.id, message = message });
            completed.Enqueue(job.id);
            while (completed.Count > 128) results.TryRemove(completed.Dequeue(), out _);
        }

        static void Validate(Settings s)
        {
            if (s == null || !s.Validate() || s.outputWidth > 16384 || s.outputHeight > 16384 ||
                s.minPoints > 4000 || s.maxObjectPoints > 4000 || s.maxDistance > 100000 ||
                Mathf.Abs(s.minX) > 100000 || Mathf.Abs(s.maxX) > 100000 ||
                Mathf.Abs(s.minY) > 100000 || Mathf.Abs(s.maxY) > 100000)
                throw new IOException("Invalid LiDAR settings");
        }
        static Homography Calibration(Settings s)
        {
            if (s.corners.Length == 0) {
                if (s.useHomography) throw new IOException("Calibrate four corners first");
                return null;
            }
            if (!Homography.TryCreate(s.corners, out Homography h))
                throw new IOException("Invalid calibration corners (TL, TR, BR, BL)");
            return h;
        }
        void Load()
        {
            try
            {
                if (!File.Exists(configPath)) return;
                var c = new Config();
                JsonUtility.FromJsonOverwrite(File.ReadAllText(configPath), c);
                Validate(c.settings);
                var h = Calibration(c.settings);
                c.display = Mathf.Clamp(c.display, 0, Mathf.Max(0, Display.displays.Length - 1));
                try {
                    c.outputLayout = LidarOutputRouter.Recover(c.outputLayout, c.display, AvailableDisplays);
                    router = new LidarOutputRouter(c.outputLayout, AvailableDisplays);
                } catch (Exception ex) {
                    error = ex.Message;
                    c.outputLayout = LidarOutputRouter.Recover(null, c.display, AvailableDisplays);
                    router = new LidarOutputRouter(c.outputLayout, AvailableDisplays);
                }
                c.display = c.outputLayout.displays[0];
                config = c; calibration = h;
            }
            catch (Exception e) { error = e.Message; }
        }
        void Save()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(configPath));
            var tmp = configPath + ".tmp";
            try {
                File.WriteAllText(tmp, JsonUtility.ToJson(config, true));
                if (File.Exists(configPath)) File.Replace(tmp, configPath, null);
                else File.Move(tmp, configPath);
            } finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }
        void ApplyLayout(OutputLayout proposed, bool preserveRegions = true)
        {
            if (proposed == null) throw new IOException("Missing output layout");
            if (detector.Remaining > 0) throw new IOException("Wait for background capture");
            // Only calibration commands may change the stored quadrilaterals.
            if (preserveRegions) proposed.regions = config.outputLayout.regions;
            var next = new LidarOutputRouter(proposed, AvailableDisplays);
            if (proposed.throughProjection) {
                string problem = marker.ProjectionCompatibility(proposed);
                if (!string.IsNullOrEmpty(problem)) throw new IOException(problem);
            }
            var old = config.outputLayout;
            int oldDisplay = config.display;
            config.outputLayout = proposed; config.display = proposed.displays[0];
            try { Save(); } catch { config.outputLayout = old; config.display = oldDisplay; throw; }
            router = next;
            testingUntil = 0; tracker.Clear(); marker.ClearSlots();
        }
        void CalibrateRegion(int display, Vector2[] corners)
        {
            if (!router.Independent || Array.IndexOf(router.Layout.displays, display) < 0)
                throw new IOException("Select an independent display first");
            if (corners == null || (corners.Length != 0 && !Homography.TryCreate(corners, out _)))
                throw new IOException("Invalid four corners (TL, TR, BR, BL)");
            var next = JsonUtility.FromJson<OutputLayout>(JsonUtility.ToJson(config.outputLayout));
            var list = new List<OutputRegion>(next.regions);
            list.RemoveAll(r => r.display == display);
            if (corners.Length != 0) list.Add(new OutputRegion { display=display, corners=(Vector2[])corners.Clone() });
            next.regions = list.ToArray();
            ApplyLayout(next, false);
        }
        void RefreshPorts() { ports = RPLidarSerial.Ports(); }
        void ClearScan()
        {
            tracker.Clear(); marker.ClearSlots(); detector.raw.Clear(); detector.foreground.Clear();
            detector.clusters.Clear(); detector.clusterInfo.Clear();
            hasFrames = false; scanHz = 0; lastScan = -100;
        }
        static string Port(string value)
        {
            var p = (value ?? "").Trim().ToUpperInvariant();
            if (!p.StartsWith("COM", StringComparison.Ordinal) || !int.TryParse(p.Substring(3), out int n) || n < 1 || n > 256)
                throw new IOException("Invalid COM port (COM1–COM256)");
            return "COM" + n;
        }
        void Execute(Command c)
        {
            if (c == null) throw new IOException("Invalid command");
            var s = config.settings;
            switch (c.action)
            {
                case "ports": RefreshPorts(); break;
                case "connect":
                    if (!WindowsSupported) throw new IOException("RPLIDAR serial requires Windows");
                    if (serial.Running) throw new IOException("Disconnect first");
                    s.port = Port(c.port);
                    Save(); testingUntil = 0; detector.CancelCapture(); capturingWasActive = false;
                    ClearScan(); acceptScans = serial.Connect(s.port);
                    if (!acceptScans) throw new IOException("Could not start serial worker");
                    break;
                case "disconnect":
                    acceptScans = false; serial.Disconnect(); testingUntil = 0;
                    detector.CancelCapture(); capturingWasActive = false; ClearScan(); break;
                case "settings":
                    if (detector.Remaining > 0) throw new IOException("Wait for background capture");
                    var proposed = c.settings;
                    if (proposed == null) throw new IOException("Missing settings");
                    // Background/corners are server-owned; only their explicit commands change them.
                    proposed.background = s.background;
                    proposed.backgroundEnabled = s.background.Length == 360 && proposed.backgroundEnabled;
                    proposed.corners = s.corners;
                    proposed.port = s.port;
                    Validate(proposed);
                    var h = Calibration(proposed);
                    config.settings = proposed; calibration = h;
                    tracker.Clear(); marker.ClearSlots(); testingUntil = 0; Save(); break;
                case "capture":
                    if (!hasFrames || !acceptScans || !serial.Running) throw new IOException("Connect LiDAR and wait for scan frames");
                    testingUntil = 0; tracker.Clear(); marker.ClearSlots(); detector.StartCapture(s); capturingWasActive = true; break;
                case "clearBackground":
                    detector.CancelCapture(); capturingWasActive = false; s.backgroundEnabled = false;
                    s.background = Array.Empty<float>(); tracker.Clear(); marker.ClearSlots(); Save(); break;
                case "calibrate":
                    if (!Homography.TryCreate(c.corners, out Homography newH)) throw new IOException("Invalid four corners (TL, TR, BR, BL)");
                    s.corners = (Vector2[])c.corners.Clone(); s.useHomography = true;
                    calibration = newH; testingUntil = 0; tracker.Clear(); marker.ClearSlots(); Save(); break;
                case "resetCalibration":
                    s.corners = Array.Empty<Vector2>(); s.useHomography = false; calibration = null;
                    tracker.Clear(); marker.ClearSlots(); Save(); break;
                case "markerSettings":
                    marker.Apply(c.marker); break;
                case "markerDelete":
                    marker.DeleteModel(c.name); break;
                case "outputLayout":
                    ApplyLayout(c.layout); break;
                case "calibrateRegion":
                    CalibrateRegion(c.display, c.corners); break;
                case "resetRegion":
                    CalibrateRegion(c.display, Array.Empty<Vector2>()); break;
                case "markerVisibility":
                    config.showMarkers = c.enabled; Save(); break;
                case "markers":
                    // Backward compatibility for older one-display web pages.
                    if (c.display < 0 || c.display >= AvailableDisplays) throw new IOException("Invalid display");
                    if (c.display != config.display) ApplyLayout(new OutputLayout { displays = new[] { c.display } });
                    config.showMarkers = c.enabled; Save(); break;
                case "test":
                    if (detector.Remaining > 0) throw new IOException("Background capture in progress");
                    if (float.IsNaN(c.x) || float.IsNaN(c.y) || float.IsInfinity(c.x) || float.IsInfinity(c.y) ||
                        c.x < 0 || c.x > OutputSize.x || c.y < 0 || c.y > OutputSize.y) throw new IOException("Invalid output pixel");
                    tracker.Clear(); marker.ClearSlots(); mapped.Clear(); mapped.Add(new Vector2(c.x, c.y));
                    testingUntil = Time.unscaledTime + 1.2f; tracker.Step(mapped, s); break;
                default: throw new IOException("Unknown LiDAR command");
            }
        }

        public void Tick()
        {
            if (disposed) return;
            for (int i = 0; i < 8 && jobs.TryDequeue(out Job job); i++)
            {
                lock (queueGate) pending--;
                bool ok = true; string message = "";
                try { Execute(JsonUtility.FromJson<Command>(job.json)); error = ""; }
                catch (Exception e) { ok = false; error = message = e.Message; }
                Publish(); Complete(job, ok, message);
            }
            float now = Time.unscaledTime;
            var s = config.settings;
            if (testingUntil > 0 && now >= testingUntil) { testingUntil = 0; tracker.Clear(); }
            if (acceptScans && serial.TryLatest(ref sequence, out Sample[] scan))
            {
                if (hasFrames && now > lastScan) scanHz = Mathf.Lerp(scanHz, 1 / (now - lastScan), .3f);
                lastScan = now; hasFrames = true;
                bool capturing = detector.Remaining > 0;
                if (router.Independent)
                    detector.Process(scan, s, p => router.TryMapIndependent(s, p, out _));
                else detector.Process(scan, s);
                if (capturing && detector.Remaining == 0) { try { Save(); } catch (Exception e) { error = e.Message; } }
                if (testingUntil <= 0)
                {
                    mapped.Clear();
                    if (!capturing && !capturingWasActive)
                    {
                        foreach (Vector2 candidate in detector.clusters)
                            if (router.TryMap(s, calibration, candidate, out var p)) mapped.Add(p);
                        tracker.Step(mapped, s);
                    }
                    else tracker.Clear();
                }
                capturingWasActive = detector.Remaining > 0;
            }
            if (!acceptScans || !serial.Running || (hasFrames && now - lastScan > 1.25f))
            {
                if (hasFrames) {
                    detector.raw.Clear(); detector.foreground.Clear(); detector.clusters.Clear(); detector.clusterInfo.Clear();
                    hasFrames = false; scanHz = 0;
                }
                if (testingUntil <= 0 && tracker.Active.Count > 0) tracker.Clear();
                if (detector.Remaining > 0) { detector.CancelCapture(); capturingWasActive = false; }
            }
            marker.Tick(tracker.Active, s, router, config.showMarkers);
            if (now >= nextPublish) { nextPublish = now + .2f; Publish(); }
        }

        static T[] SamplePoints<T>(List<T> list, int max)
        {
            int n = Math.Min(list.Count, max);
            var a = new T[n];
            for (int i = 0; i < n; i++) a[i] = list[(int)((long)i * list.Count / n)];
            return a;
        }
        void Publish()
        {
            var s = config.settings;
            var roi = new[] { new Vector2(s.minX,s.minY), new Vector2(s.maxX,s.minY), new Vector2(s.maxX,s.maxY), new Vector2(s.minX,s.maxY) };
            for (int i = 0; i < roi.Length; i++) roi[i] = s.ToWorld(roi[i]);
            stateJson = JsonUtility.ToJson(new State {
                settings = s, layout = config.outputLayout, logicalWidth = router.Width(s), logicalHeight = s.outputHeight,
                projectionAvailable = marker.ProjectionAvailable, projectionActive = marker.ProjectionActive,
                projectionMode = marker.ProjectionMode, projectionDisplays = marker.ProjectionDisplays, projectionTiles = marker.ProjectionTiles,
                projectionError = marker.ProjectionError,
                status = serial.Status, error = error, ports = ports, supported = WindowsSupported,
                running = serial.Running, hasFrames = hasFrames, scanHz = scanHz, rawCount = detector.raw.Count,
                foregroundCount = detector.foreground.Count, acceptedCount = detector.clusters.Count, captureRemaining = detector.Remaining,
                showMarkers = config.showMarkers, display = config.display, displayCount = AvailableDisplays, testing = testingUntil > 0,
                raw = SamplePoints(detector.raw, 2400), foreground = SamplePoints(detector.foreground, 2000),
                clusters = SamplePoints(detector.clusterInfo, 500), roi = roi, touches = tracker.Active.ToArray()
            });
        }
        public void Dispose()
        {
            lock (queueGate) { if (disposed) return; disposed = true; }
            serial.Dispose(); tracker.Clear();
            marker.Dispose();
        }
    }
}
