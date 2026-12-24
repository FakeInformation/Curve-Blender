using System.Collections;
using UnityEngine.Networking;
using UnityEngine.Video;

using UnityEngine;
using System;
using System.Net;
using System.IO;
using System.Text;
using System.Threading;
using System.Collections.Concurrent;

public class UnityHttpServer : MonoBehaviour
{
    [Header("Server Settings")]
    public string host = "+";
    public int port = 8080;

    [Header("Geometry Warp")]
    public GeometryWarp geometryWarp;
    public ProjectionManager projectionManager;
    private volatile string projectionState = "{}";
    private readonly ConcurrentQueue<string> projectionJobs = new ConcurrentQueue<string>();
    private volatile string[] warpStates = new string[ProjectionManager.MaxOutputs];
    private string[] resizeIds = new string[ProjectionManager.MaxOutputs];
    private GeometryWarp Warp(int i) => projectionManager != null ? projectionManager.GetWarp(i) : i == 0 ? geometryWarp : null;

    private HttpListener listener;
    private Thread serverThread;
    private volatile bool running;

    public VideoPlayer videoPlayer;
    public int maxUploadMB = 2048;

    [Header("Cover Image")]
    public RenderTexture coverTargetTexture;
    private CoverImageManager coverImageManager;
    private readonly ConcurrentQueue<Action> coverJobs = new ConcurrentQueue<Action>();
    private string coverFolder;
    private string soundFolder;
    private LidarA1.LidarWebController lidar;
    public LidarA1.LidarWebController Lidar => lidar;
    private volatile string coverError = "";

    private string videoPath, configPath;
    private long uploadLimit;
    private volatile string videoState = "{}";
    private readonly ConcurrentQueue<VideoJob> videoJobs = new ConcurrentQueue<VideoJob>();
    private string current = "", autoFile = "", videoError = "";
    private bool playWhenReady;
    private float volume = 1;
    private bool mute;
    private string videoAspectMode = "fit";
    private string AspectPath => Path.Combine(Application.persistentDataPath, "video-aspect.txt");

    private void SetVideoAspectRatio(string mode, bool save)
    {
        switch (mode)
        {
            case "fit": videoPlayer.aspectRatio = VideoAspectRatio.FitInside; break;
            case "fill": videoPlayer.aspectRatio = VideoAspectRatio.FitOutside; break;
            case "stretch": videoPlayer.aspectRatio = VideoAspectRatio.Stretch; break;
            default: throw new IOException("Invalid aspect mode");
        }
        videoAspectMode = mode;
        if (save) File.WriteAllText(AspectPath, mode);
    }

    private void LoadVideoAspectRatio()
    {
        try
        {
            SetVideoAspectRatio(File.Exists(AspectPath) ? File.ReadAllText(AspectPath).Trim() : "fit", false);
        }
        catch (Exception e)
        {
            Debug.LogWarning("Video aspect: " + e.Message);
            SetVideoAspectRatio("fit", false);
        }
    }
    [Serializable] private class VideoJob 
    { 
        public string action, name; public CustomTimelineManager.Config custom; public QueueConfig queue; public int index; 
        public float value; 
        public bool enabled; 
    }
    
    [Serializable] private class VideoList { public string[] files; }
    [Serializable] private class Playback { public QueueConfig queue; public int queueIndex; public bool queueActive; public string name, autoFile, status, error, aspectMode; public double time, duration; public float volume; public bool loop, mute, seekable; }
    private CustomTimelineManager customTimeline;
    private volatile string customState = "{}";
    private string htmlPath;
    private volatile string warpState = "{}";
    private string lastResizeId = "";

    private readonly ConcurrentQueue<string> commands =
        new ConcurrentQueue<string>();

    [Serializable]
    public class WarpCommand
    {
        public string type;
        public int projectorIndex;
        public int pointIndex;
        public float x;
        public float y;

        public int columns, rows;
        public bool preserve;
        public string requestId;
    }

    [Serializable]
    public class WarpState
    {
        public int columns;
        public int rows;
        public Vector2[] points;
        public string resizeId;
    }

    IEnumerator Start()
    {
        Application.runInBackground = true;

        string root = Application.streamingAssetsPath;
#if UNITY_ANDROID && !UNITY_EDITOR
        root = Application.persistentDataPath;
        foreach (string relative in new[] { "Web/index.html", "Web/css/bootstrap.min.css", "Web/css/style.css", "Web/js/bootstrap.bundle.min.js", "Web/js/app.js", "Web/js/language.js", "Web/js/summary.js", "Web/js/lidar.js", "Web/css/timeline.css", "Web/css/lidar.css" })
        {
            string destination = Path.Combine(root, relative);
            using (var request = UnityWebRequest.Get(Application.streamingAssetsPath + "/" + relative))
            {
                yield return request.SendWebRequest();
                if (request.result != UnityWebRequest.Result.Success)
                {
                    Debug.LogError("Web extraction failed: " + relative + " " + request.error);
                    yield break;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(destination));
                File.WriteAllBytes(destination, request.downloadHandler.data);
            }
        }
#endif
        edgePresetFolder = Path.Combine(root, "presets", "edge-blending");
        Directory.CreateDirectory(edgePresetFolder);
        htmlPath = Path.Combine(root, "Web", "index.html");

        if (Warp(0) == null)
        {
            Debug.LogError("GeometryWarp is not assigned.");
            yield break;
        }

        videoPath = Path.Combine(root, "video");
        configPath = Path.Combine(Application.persistentDataPath, "video-autoplay.txt");
        uploadLimit = Math.Max(1, maxUploadMB) * 1024L * 1024L;
        Directory.CreateDirectory(videoPath);
        soundFolder = Path.Combine(root, "sound");
        Directory.CreateDirectory(soundFolder);

        if (projectionManager != null) projectionManager.Initialize(videoPlayer);
        coverImageManager = new CoverImageManager();
        coverImageManager.targetTexture = projectionManager != null ? projectionManager.sourceTexture : coverTargetTexture;
        coverImageManager.Init(videoPlayer);
        coverImageManager.OnCoverFinished += PlayAutoVideo;

        coverFolder = coverImageManager.Folder;

        if (videoPlayer != null)
        {
            videoPlayer.playOnAwake = false;
            videoPlayer.Stop();
            videoPlayer.source = VideoSource.Url;
            LoadVideoAspectRatio();
            LoadQueue();
            var timelineAudio = gameObject.AddComponent<AudioSource>(); timelineAudio.playOnAwake = false; timelineAudio.spatialBlend = 0;
            customTimeline = new CustomTimelineManager(videoPath, coverImageManager, videoPlayer, ValidVideo, (name, aspect) => { SetVideoAspectRatio(aspect, false); SelectVideo(name, true); }, () => { playWhenReady = false; videoPlayer.Stop(); coverImageManager.Idle(false); }, () => { playWhenReady = false; videoPlayer.Stop(); coverImageManager.Idle(true); }, soundFolder, timelineAudio);
            customTimeline.Load();
            videoPlayer.errorReceived += (vp, error) =>
            {
                if (customTimeline != null && customTimeline.Active) { customTimeline.Fail(error); return; }
                videoError = error;
                playWhenReady = false;

                vp.Stop();
                ExitQueue();
                coverImageManager.EndVideo();
            };

            videoPlayer.prepareCompleted += vp =>
            {
                ApplyAudio();

                if (playWhenReady)
                {
                    coverImageManager.BeginVideo();

                    vp.Play();
                }
            };

            videoPlayer.loopPointReached += vp =>
            {
                if (customTimeline != null && customTimeline.Active) { customTimeline.VideoEnded(); return; }
                if (!vp.isLooping)
                {
                    if (queueActive && StartQueue(queueIndex + 1, 1)) return;
                    ExitQueue();
                    playWhenReady = false;

                    vp.Stop();

                    coverImageManager.EndVideo();
                }
            };

            videoPlayer.isLooping = false;
            if (customTimeline.Enabled) customTimeline.EnterMode();
            else if (queueConfig.auto && !coverImageManager.HasCover && !queueActive) PlayAutoVideo();
            customState = customTimeline.State();
        }

        PublishVideo();
        UpdateWarpState();
        lidar = new LidarA1.LidarWebController();
        StartServer();
        yield break;
    }

    private void StartServer()
    {
        try
        {
            listener = new HttpListener();

            string url = $"http://{host}:{port}/";

            listener.Prefixes.Add(url);
            listener.Start();

            running = true;

            serverThread = new Thread(ServerLoop);
            serverThread.IsBackground = true;
            serverThread.Start();

            Debug.Log("HTTP Server started: " + url);
        }
        catch (Exception e)
        {
            running = false;
            listener?.Close();

            Debug.LogError(
                "HTTP Server Error: " + e.Message
            );
        }
    }

    private void ServerLoop()
    {
        while (running)
        {
            HttpListenerContext context;

            try
            {
                context = listener.GetContext();
            }
            catch
            {
                break;
            }

            try
            {
                HandleRequest(context);
            }
            catch
            {
                try
                {
                    SendResponse(
                        context,
                        "{\"error\":\"Server error\"}",
                        "application/json",
                        500
                    );
                }
                catch { }
            }
        }
    }

    private string edgePresetFolder;
    [Serializable] private class EdgeOutput { public int blendMode; public float left,right,top,bottom,blendPower,blendGamma,brightness,gamma,red,green,blue,blackLevel; }
    [Serializable] private class EdgePreset { public string id,name,updated; public EdgeOutput[] outputs; }
    [Serializable] private class EdgeList { public EdgePreset[] items; }
    private bool ValidEdge(EdgePreset p) {
        if(p==null || string.IsNullOrWhiteSpace(p.name) || p.name.Length>100 || p.outputs==null || p.outputs.Length<1 || p.outputs.Length>ProjectionManager.MaxOutputs) return false;
        foreach(var o in p.outputs) {
            if(o==null || o.blendMode<0 || o.blendMode>2) return false;
            float[] v={o.left,o.right,o.top,o.bottom,o.blendPower,o.blendGamma,o.brightness,o.gamma,o.red,o.green,o.blue,o.blackLevel};
            float[] lo={0,0,0,0,.1f,.1f,0,.1f,0,0,0,0}, hi={.5f,.5f,.5f,.5f,5,4,2,4,2,2,2,.2f};
            for(int i=0;i<v.Length;i++) if(float.IsNaN(v[i])||float.IsInfinity(v[i])||v[i]<lo[i]||v[i]>hi[i]) return false;
        } return true;
    }
    private void HandleEdgePreset(HttpListenerContext c,string path,string method) {
        if(method=="GET" && path=="/api/edge-presets/list") {
            var items=new System.Collections.Generic.List<EdgePreset>();
            foreach(var file in Directory.GetFiles(edgePresetFolder,"*.json")) { try { var p=JsonUtility.FromJson<EdgePreset>(File.ReadAllText(file)); Guid g; if(ValidEdge(p)&&Guid.TryParseExact(p.id,"N",out g)&&Path.GetFileNameWithoutExtension(file)==p.id) items.Add(p); } catch {} }
            items.Sort((a,b)=>string.Compare(b.updated,a.updated,StringComparison.Ordinal));
            SendResponse(c,JsonUtility.ToJson(new EdgeList{items=items.ToArray()}),"application/json");return;
        }
        if(method!="POST" || (path!="/api/edge-presets/save" && path!="/api/edge-presets/delete")) {SendResponse(c,"Not found","text/plain",404);return;}
        if(c.Request.ContentLength64<=0||c.Request.ContentLength64>65536||!(c.Request.ContentType??"").StartsWith("application/json")){SendResponse(c,"Invalid request","text/plain",400);return;}
        EdgePreset item; try {using(var r=new StreamReader(c.Request.InputStream)) item=JsonUtility.FromJson<EdgePreset>(r.ReadToEnd());} catch {SendResponse(c,"Invalid JSON","text/plain",400);return;}
        if(item==null){SendResponse(c,"Invalid preset","text/plain",400);return;}
        bool create=string.IsNullOrEmpty(item.id); Guid id;
        if(create && path.EndsWith("/save")) item.id=Guid.NewGuid().ToString("N");
        if(!Guid.TryParseExact(item.id,"N",out id)){SendResponse(c,"Invalid ID","text/plain",400);return;}
        string target=Path.Combine(edgePresetFolder,item.id+".json");
        if(!create&&!File.Exists(target)){SendResponse(c,"Not found","text/plain",404);return;}
        if(path.EndsWith("/delete")){File.Delete(target);SendResponse(c,"{}","application/json");return;}
        if(!ValidEdge(item)){SendResponse(c,"Invalid preset values","text/plain",400);return;}
        item.name=item.name.Trim();item.updated=DateTime.UtcNow.ToString("o");
        string temp=target+".part";try{File.WriteAllText(temp,JsonUtility.ToJson(item,true));if(File.Exists(target))File.Replace(temp,target,null);else File.Move(temp,target);}finally{if(File.Exists(temp))File.Delete(temp);}
        SendResponse(c,JsonUtility.ToJson(item),"application/json");
    }

    private void HandleRequest(HttpListenerContext context)
    {
        string path = context.Request.Url.AbsolutePath;
        string method = context.Request.HttpMethod;
        if (path.StartsWith("/api/lidar/", StringComparison.Ordinal)) { HandleLidar(context, path, method); return; }
        if(path.StartsWith("/api/edge-presets/",StringComparison.Ordinal)){HandleEdgePreset(context,path,method);return;}

        if (method == "GET" && path == "/api/projection/preview") {
            int index;
            if (!int.TryParse(context.Request.QueryString["index"], out index) || index < 0 || index >= ProjectionManager.MaxOutputs) { SendResponse(context,"Invalid index","text/plain",400); return; }
            byte[] bytes = projectionManager != null ? projectionManager.Preview(index) : null;
            if (bytes == null) { SendResponse(context,"Preview not ready","text/plain",404); return; }
            context.Response.ContentType="image/jpeg"; context.Response.Headers["Cache-Control"]="no-store"; context.Response.ContentLength64=bytes.Length;
            try { context.Response.OutputStream.Write(bytes,0,bytes.Length); } finally { context.Response.Close(); } return;
        }
        if (path == "/api/projection") {
            if (method == "GET") { SendResponse(context, projectionState, "application/json"); return; }
            if (method == "POST" && context.Request.ContentLength64 > 0 && context.Request.ContentLength64 <= 65536 && (context.Request.ContentType ?? "").StartsWith("application/json")) { using (var r = new StreamReader(context.Request.InputStream)) projectionJobs.Enqueue(r.ReadToEnd()); SendResponse(context, "{\"status\":\"queued\"}", "application/json", 202); return; }
            SendResponse(context, "Invalid request", "text/plain", 400); return;
        }
        if (method == "GET" && path == "/api/custom/status") { SendResponse(context, customState, "application/json"); return; }
        if (path.StartsWith("/api/sound/", StringComparison.Ordinal)) {
            if ((method == "GET" || method == "HEAD") && path == "/api/sound/stream") {
                ThreadPool.QueueUserWorkItem(_ => { try { StreamSound(context); } catch { try { context.Response.Abort(); } catch { } } });
            } else HandleSound(context, path, method);
            return;
        }
        if (path.StartsWith("/api/cover/", StringComparison.Ordinal)) { HandleCover(context, path, method); return; }

        if (method == "GET" && (path.StartsWith("/css/", StringComparison.Ordinal) || path.StartsWith("/js/", StringComparison.Ordinal)))
        {
            string folder = path.StartsWith("/css/", StringComparison.Ordinal) ? "css" : "js";
            string name = path.Substring(folder.Length + 2);
            string ext = folder == "css" ? ".css" : ".js";

            if (string.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains("/") || name.Contains("\\") || !name.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                SendResponse(context, "Not found", "text/plain", 404);
                return;
            }

            string file = Path.Combine(Path.GetDirectoryName(htmlPath), folder, name);

            if (!File.Exists(file))
            {
                SendResponse(context, "Not found", "text/plain", 404);
                return;
            }

            SendResponse(context, File.ReadAllText(file), folder == "css" ? "text/css" : "application/javascript");

            return;
        }

        if ((method == "GET" || method == "HEAD") && path == "/api/video/stream")
        {
            ThreadPool.QueueUserWorkItem(_ => { try { StreamVideo(context); } catch { try { context.Response.Abort(); } catch { } } });
            return;
        }

        if (path.StartsWith("/api/video/", StringComparison.Ordinal)) { HandleVideo(context, path, method); return; }

        if (method == "GET" && path == "/")
        {
            if (!File.Exists(htmlPath))
            {
                SendResponse(
                    context,
                    "index.html not found",
                    "text/plain",
                    404
                );
                return;
            }

            SendResponse(
                context,
                File.ReadAllText(htmlPath),
                "text/html"
            );
        }
        else if (method == "GET" && path == "/api/status")
        {
            SendResponse(
                context,
                "{\"status\":\"online\"}",
                "application/json"
            );
        }
        else if (method == "GET" && path == "/api/warp")
        {
            SendResponse(
                context,
                warpStates[int.TryParse(context.Request.QueryString["projector"], out int idx) && idx >= 0 && idx < ProjectionManager.MaxOutputs ? idx : 0],
                "application/json"
            );
        }
        else if (method == "POST" && path == "/api/warp/update")
        {
            long length = context.Request.ContentLength64;

            if (length <= 0 || length > 4096)
            {
                SendResponse(
                    context,
                    "{\"error\":\"Invalid body size\"}",
                    "application/json",
                    400
                );
                return;
            }

            if (!(context.Request.ContentType ?? "")
                .StartsWith(
                    "application/json",
                    StringComparison.OrdinalIgnoreCase))
            {
                SendResponse(
                    context,
                    "{\"error\":\"JSON required\"}",
                    "application/json",
                    415
                );
                return;
            }

            using (StreamReader reader = new StreamReader(
                context.Request.InputStream,
                context.Request.ContentEncoding))
            {
                string json = reader.ReadToEnd();
                commands.Enqueue(json);
            }

            SendResponse(
                context,
                "{\"status\":\"queued\"}",
                "application/json",
                202
            );
        }

        else if (method == "POST" && path == "/api/warp/reset")
        {
            if (!(context.Request.ContentType ?? "")
                .StartsWith(
                    "application/json",
                    StringComparison.OrdinalIgnoreCase))
            {
                SendResponse(
                    context,
                    "{\"error\":\"JSON required\"}",
                    "application/json",
                    415
                );
                return;
            }

            commands.Enqueue(
                "{\"type\":\"warp.reset\"}"
            );

            SendResponse(
                context,
                "{\"status\":\"queued\"}",
                "application/json",
                202
            );
        }

        else
        {
            SendResponse(
                context,
                "{\"error\":\"Not found\"}",
                "application/json",
                404
            );
        }
    }

    void Update()
    {
        try { lidar?.Tick(); } catch (Exception e) { Debug.LogWarning("LiDAR: " + e.Message); }
        if (projectionManager != null) {
            for (int i = 0; i < 32 && projectionJobs.TryDequeue(out string jobJson); i++) { projectionManager.Command(jobJson); UpdateWarpState(); }
            projectionState = projectionManager.State();
        }
        for (int i = 0; i < 16 && coverJobs.TryDequeue(out Action action); i++)
        {
            try { action(); coverError = ""; }
            catch (Exception e) { coverError = e.Message; }
        }

        for (int i = 0; i < 32 && videoJobs.TryDequeue(out VideoJob job); i++)
        {
            try { ExecuteVideo(job); }
            catch (Exception e) { videoError = e.Message; }
        }
        if (customTimeline != null) { customTimeline.Tick(); customState = customTimeline.State(); }
        PublishVideo();
        bool changed = false;
        int processed = 0;

        while (processed < 256 && commands.TryDequeue(out string json))
        {
            processed++;

            try
            {
                WarpCommand cmd =
                    JsonUtility.FromJson<WarpCommand>(json);

                if (cmd == null || cmd.projectorIndex < 0 || cmd.projectorIndex >= ProjectionManager.MaxOutputs || Warp(cmd.projectorIndex) == null)
                    continue;

                var warp = Warp(cmd.projectorIndex);
                switch (cmd.type)
                {
                    case "warp.update":

                        if (float.IsNaN(cmd.x) ||
                            float.IsNaN(cmd.y) ||
                            float.IsInfinity(cmd.x) ||
                            float.IsInfinity(cmd.y))
                            break;

                        warp.SetControlPoint(
                            cmd.pointIndex,
                            Mathf.Clamp(cmd.x, -0.5f, 1.5f),
                            Mathf.Clamp(cmd.y, -0.5f, 1.5f)
                        );

                        changed = true;
                        break;

                    case "warp.resize":

                        if (cmd.columns < 2 || cmd.columns > 17 ||
                            cmd.rows < 2 || cmd.rows > 17)
                            break;

                        warp.ResizeGrid(
                            cmd.columns,
                            cmd.rows,
                            cmd.preserve
                        );

                        resizeIds[cmd.projectorIndex] = cmd.requestId;

                        changed = true;
                        break;

                    case "warp.reset":

                        warp.ResetControlPoints();

                        changed = true;
                        break;
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning(e.Message);
            }
        }

        if (changed)
            UpdateWarpState();
    }

    private void StreamVideo(HttpListenerContext c)
    {
        string name = c.Request.QueryString["name"];
        if (!ValidVideo(name)) { SendResponse(c, "Invalid filename", "text/plain", 400); return; }
        string file = Path.Combine(videoPath, name);
        if (!File.Exists(file)) { SendResponse(c, "Not found", "text/plain", 404); return; }
        using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            long size = input.Length, start = 0, end = size - 1;
            var response = c.Response;
            response.Headers["Accept-Ranges"] = "bytes";
            response.Headers["Cache-Control"] = "no-store";
            string range = c.Request.Headers["Range"];
            if (!string.IsNullOrEmpty(range))
            {
                string[] parts = range.StartsWith("bytes=") ? range.Substring(6).Split('-') : new string[0];
                long n;
                bool valid = parts.Length == 2 && size > 0;
                if (valid && parts[0] == "") { valid = long.TryParse(parts[1], out n) && n > 0; if (valid) start = Math.Max(0, size - n); }
                else if (valid) { valid = long.TryParse(parts[0], out start) && start >= 0 && start < size; if (valid && parts[1] != "") { valid = long.TryParse(parts[1], out n) && n >= start; if (valid) end = Math.Min(n, end); } }
                if (!valid) { response.StatusCode = 416; response.Headers["Content-Range"] = "bytes */" + size; response.ContentLength64 = 0; response.Close(); return; }
                response.StatusCode = 206;
                response.Headers["Content-Range"] = $"bytes {start}-{end}/{size}";
            }
            string ext = Path.GetExtension(name).ToLowerInvariant();
            response.ContentType = ext == ".webm" ? "video/webm" : ext == ".mov" ? "video/quicktime" : "video/mp4";
            long remaining = end - start + 1;
            response.ContentLength64 = remaining;
            try { if (c.Request.HttpMethod != "HEAD") { input.Position = start; byte[] buffer = new byte[65536]; while (remaining > 0) { int count = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining)); if (count == 0) break; response.OutputStream.Write(buffer, 0, count); remaining -= count; } } }
            finally { response.Close(); }
        }
    }

    [Serializable] private class SoundItem { public string name; public long size; }
    [Serializable] private class SoundList { public SoundItem[] files; }
    private static bool ValidSound(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 180 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.IndexOfAny(new[] {'/', '\\', ':', '*', '?', '"', '<', '>', '|'}) >= 0) return false;
        string ext = Path.GetExtension(name).ToLowerInvariant();
        return ext == ".mp3" || ext == ".wav" || ext == ".ogg" || ext == ".m4a" || ext == ".aac" || ext == ".flac";
    }
    private void HandleSound(HttpListenerContext c, string path, string method)
    {
        if (method == "GET" && path == "/api/sound/list") {
            var files = new System.Collections.Generic.List<SoundItem>();
            foreach (string f in Directory.GetFiles(soundFolder)) {
                var info = new FileInfo(f);
                if (ValidSound(info.Name)) files.Add(new SoundItem { name = info.Name, size = info.Length });
            }
            files.Sort((a,b) => StringComparer.OrdinalIgnoreCase.Compare(a.name,b.name));
            SendResponse(c, JsonUtility.ToJson(new SoundList { files = files.ToArray() }), "application/json"); return;
        }
        if (method != "POST" || (path != "/api/sound/upload" && path != "/api/sound/delete")) { SendResponse(c,"Not found","text/plain",404); return; }
        string name = c.Request.QueryString["name"];
        if (!ValidSound(name)) { SendResponse(c,"Invalid filename","text/plain",400); return; }
        string target = Path.Combine(soundFolder,name);
        if (path == "/api/sound/delete") {
            
            if (!File.Exists(target)) { SendResponse(c,"Not found","text/plain",404); return; }
            File.Delete(target); coverJobs.Enqueue(() => customTimeline?.PruneMissing()); SendResponse(c,"Deleted","text/plain"); return;
        }
        long size = c.Request.ContentLength64;
        if (size <= 0 || size > uploadLimit) { SendResponse(c,"Invalid size or upload limit exceeded","text/plain",413); return; }
        if (c.Request.ContentType != "application/octet-stream") { SendResponse(c,"Binary required","text/plain",415); return; }
        if (File.Exists(target)) { SendResponse(c,"File already exists","text/plain",409); return; }
        string temp = Path.Combine(soundFolder,Guid.NewGuid().ToString("N") + ".part");
        try {
            using (var f = new FileStream(temp,FileMode.CreateNew)) {
                byte[] buffer = new byte[65536]; long total = 0; int n;
                while ((n = c.Request.InputStream.Read(buffer,0,buffer.Length)) > 0) { total += n; if (total > size) throw new IOException("Invalid size"); f.Write(buffer,0,n); }
                if (total != size) throw new IOException("Incomplete upload");
            }
            File.Move(temp,target); SendResponse(c,"Uploaded","text/plain",201);
        } finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private void StreamSound(HttpListenerContext c)
    {
        string name = c.Request.QueryString["name"];
        if (!ValidSound(name)) { SendResponse(c, "Invalid filename", "text/plain", 400); return; }
        string file = Path.Combine(soundFolder, name);
        if (!File.Exists(file)) { SendResponse(c, "Not found", "text/plain", 404); return; }
        using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            long size = input.Length, start = 0, end = size - 1;
            var response = c.Response;
            response.Headers["Accept-Ranges"] = "bytes";
            response.Headers["Cache-Control"] = "no-store";
            string range = c.Request.Headers["Range"];
            if (!string.IsNullOrEmpty(range))
            {
                string[] parts = range.StartsWith("bytes=") ? range.Substring(6).Split('-') : new string[0];
                long n;
                bool valid = parts.Length == 2 && size > 0;
                if (valid && parts[0] == "") { valid = long.TryParse(parts[1], out n) && n > 0; if (valid) start = Math.Max(0, size - n); }
                else if (valid) { valid = long.TryParse(parts[0], out start) && start >= 0 && start < size; if (valid && parts[1] != "") { valid = long.TryParse(parts[1], out n) && n >= start; if (valid) end = Math.Min(n, end); } }
                if (!valid) { response.StatusCode = 416; response.Headers["Content-Range"] = "bytes */" + size; response.ContentLength64 = 0; response.Close(); return; }
                response.StatusCode = 206;
                response.Headers["Content-Range"] = $"bytes {start}-{end}/{size}";
            }
            string ext = Path.GetExtension(name).ToLowerInvariant();
            response.ContentType = ext == ".mp3" ? "audio/mpeg" : ext == ".wav" ? "audio/wav" : ext == ".ogg" ? "audio/ogg" : ext == ".m4a" ? "audio/mp4" : ext == ".aac" ? "audio/aac" : "audio/flac";
            long remaining = end - start + 1;
            response.ContentLength64 = remaining;
            try { if (c.Request.HttpMethod != "HEAD") { input.Position = start; byte[] buffer = new byte[65536]; while (remaining > 0) { int count = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining)); if (count == 0) break; response.OutputStream.Write(buffer, 0, count); remaining -= count; } } }
            finally { response.Close(); }
        }
    }

    private bool ValidVideo(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 180 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains("/") || name.Contains("\\") || name.Contains(":")) return false;
        string ext = Path.GetExtension(name).ToLowerInvariant();
        return ext == ".mp4" || ext == ".mov" || ext == ".webm" || ext == ".m4v";
    }

    private void HandleVideo(HttpListenerContext c, string path, string method)
    {
        if (method == "GET" && path == "/api/video/status") { SendResponse(c, videoState, "application/json"); return; }
        if (method == "GET" && path == "/api/video/list")
        {
            var names = new System.Collections.Generic.List<string>();
            foreach (string f in Directory.GetFiles(videoPath)) if (ValidVideo(Path.GetFileName(f))) names.Add(Path.GetFileName(f));
            names.Sort(); SendResponse(c, JsonUtility.ToJson(new VideoList { files = names.ToArray() }), "application/json"); return;
        }
        if (method == "POST" && path == "/api/video/upload")
        {
            string name = c.Request.QueryString["name"];
            long size = c.Request.ContentLength64;
            if (!ValidVideo(name)) { SendResponse(c, "Invalid filename", "text/plain", 400); return; }
            if (size <= 0 || size > uploadLimit) { SendResponse(c, "Invalid size or upload limit exceeded", "text/plain", 413); return; }
            if (c.Request.ContentType != "application/octet-stream") { SendResponse(c, "Binary required", "text/plain", 415); return; }
            string target = Path.Combine(videoPath, name), temp = Path.Combine(videoPath, Guid.NewGuid().ToString("N") + ".part");
            try
            {
                if (File.Exists(target)) { SendResponse(c, "File already exists", "text/plain", 409); return; }
                using (var f = new FileStream(temp, FileMode.CreateNew))
                {
                    byte[] b = new byte[65536]; long total = 0; int n;
                    while ((n = c.Request.InputStream.Read(b, 0, b.Length)) > 0) { total += n; if (total > size) throw new IOException("Invalid size"); f.Write(b, 0, n); }
                    if (total != size) throw new IOException("Incomplete upload");
                }
                File.Move(temp, target); SendResponse(c, "Upload complete", "text/plain", 201);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            return;
        }
        if (method == "POST" && path == "/api/video/control")
        {
            if (c.Request.ContentLength64 <= 0 || c.Request.ContentLength64 > 131072 || !(c.Request.ContentType ?? "").StartsWith("application/json")) { SendResponse(c, "Invalid request", "text/plain", 400); return; }
            using (var reader = new StreamReader(c.Request.InputStream))
            {
                var job = JsonUtility.FromJson<VideoJob>(reader.ReadToEnd());
                if (job == null) { SendResponse(c, "Invalid command", "text/plain", 400); return; }
                videoJobs.Enqueue(job);
            }
            SendResponse(c, "{\"status\":\"queued\"}", "application/json", 202); return;
        }
        SendResponse(c, "Not found", "text/plain", 404);
    }

    private void HandleLidar(HttpListenerContext c, string path, string method)
    {
        if (lidar == null) { SendResponse(c, "LiDAR unavailable", "text/plain", 503); return; }

        if (lidar.TryHandleMarkerRequest(c, path, method)) return;

        if (method == "GET" && path == "/api/lidar/state") {
            SendResponse(c, lidar.StateJson, "application/json"); return;
        }   
        if (method == "GET" && path == "/api/lidar/result") {
            string id = c.Request.QueryString["id"];
            if (!Guid.TryParseExact(id, "N", out _)) { SendResponse(c, "Invalid ID", "text/plain", 400); return; }
            if (lidar.TryResult(id, out string result)) SendResponse(c, result, "application/json");
            else SendResponse(c, "{\"done\":false}", "application/json");
            return;
        }
        if (method == "POST" && path == "/api/lidar/command") {
            if (c.Request.ContentLength64 <= 0 || c.Request.ContentLength64 > 65536 ||
                !(c.Request.ContentType ?? "").StartsWith("application/json", StringComparison.OrdinalIgnoreCase)) {
                SendResponse(c, "Invalid command", "text/plain", 400); return;
            }
            string json;
            using (var reader = new StreamReader(c.Request.InputStream, c.Request.ContentEncoding)) json = reader.ReadToEnd();
            if (!lidar.TryEnqueue(json, out string id)) { SendResponse(c, "LiDAR busy", "text/plain", 503); return; }
            SendResponse(c, "{\"id\":\"" + id + "\"}", "application/json", 202); return;
        }
        SendResponse(c, "Not found", "text/plain", 404);
    }

    private void HandleCover(HttpListenerContext c, string path, string method)
    {
        string name = c.Request.QueryString["name"];
        if (method == "GET" && path == "/api/cover/config") { SendResponse(c, coverImageManager.ConfigJson, "application/json"); return; }
        if (method == "GET" && path == "/api/cover/status") { SendResponse(c, coverImageManager.StatusJson, "application/json"); return; }
        if (method == "GET" && path == "/api/cover/error") { SendResponse(c, coverError, "text/plain"); return; }
        if (method == "GET" && path == "/api/cover/list")
        {
            var names = new System.Collections.Generic.List<string>();
            foreach (string f in Directory.GetFiles(coverFolder)) if (CoverImageManager.ValidName(Path.GetFileName(f))) names.Add(Path.GetFileName(f));
            names.Sort(); SendResponse(c, JsonUtility.ToJson(new VideoList { files = names.ToArray() }), "application/json"); return;
        }
        if (method == "GET" && path == "/api/cover/image" && CoverImageManager.ValidName(name))
        {
            string file = Path.Combine(coverFolder, name);
            if (!File.Exists(file)) { SendResponse(c, "Not found", "text/plain", 404); return; }
            byte[] bytes = File.ReadAllBytes(file); c.Response.ContentType = Path.GetExtension(name).ToLowerInvariant() == ".png" ? "image/png" : "image/jpeg";
            c.Response.Headers["Cache-Control"] = "no-store"; c.Response.ContentLength64 = bytes.Length; try { c.Response.OutputStream.Write(bytes, 0, bytes.Length); } finally { c.Response.Close(); }
            return;
        }
        if (method == "POST" && path == "/api/cover/upload" && CoverImageManager.ValidName(name))
        {
            long size = c.Request.ContentLength64;
            if (size <= 0 || size > 20 * 1024 * 1024 || c.Request.ContentType != "application/octet-stream") { SendResponse(c, "Invalid upload (max 20 MB)", "text/plain", 400); return; }
            string file = Path.Combine(coverFolder, name), temp = Path.Combine(coverFolder, Guid.NewGuid().ToString("N") + ".part");
            if (File.Exists(file)) { SendResponse(c, "File already exists", "text/plain", 409); return; }
            try { using (var f = File.Create(temp)) { c.Request.InputStream.CopyTo(f); if (f.Length != size) throw new IOException("Incomplete upload"); } File.Move(temp, file); SendResponse(c, "Uploaded", "text/plain", 201); } finally { if (File.Exists(temp)) File.Delete(temp); }
            return;
        }
        if (method == "POST" && path == "/api/cover/config")
        {
            if (c.Request.ContentLength64 <= 0 || c.Request.ContentLength64 > 131072 || !(c.Request.ContentType ?? "").StartsWith("application/json")) { SendResponse(c, "Invalid request", "text/plain", 400); return; }
            string json; using (var reader = new StreamReader(c.Request.InputStream, c.Request.ContentEncoding)) json = reader.ReadToEnd();
            coverJobs.Enqueue(() => coverImageManager.Save(json)); SendResponse(c, "{\"status\":\"queued\"}", "application/json", 202); return;
        }
        if (method == "POST" && path == "/api/cover/delete" && CoverImageManager.ValidName(name))
        {
            coverJobs.Enqueue(() => { customTimeline?.StopIfCurrent("image", name); coverImageManager.Delete(name); customTimeline?.PruneMissing(); }); SendResponse(c, "{\"status\":\"queued\"}", "application/json", 202); return;
        }
        SendResponse(c, "Not found", "text/plain", 404);
    }

    [Serializable] private class QueueConfig { public string[] items = new string[0]; public string[] aspects = new string[0]; public bool loop, auto; }
    private QueueConfig queueConfig = new QueueConfig();
    private string QueuePath => Path.Combine(Application.persistentDataPath, "video-queue.json");
    private int queueIndex = -1;
    private bool queueActive, previousLoop;
    private static void NormalizeQueueAspects(QueueConfig q)
    {
        var old = q.aspects;
        q.aspects = new string[q.items.Length];
        for (int i = 0; i < q.items.Length; i++)
        {
            string mode = old != null && i < old.Length ? old[i] : "fit";
            q.aspects[i] = mode == "fill" || mode == "stretch" ? mode : "fit";
        }
    }
    private void LoadQueue() { try { if (File.Exists(QueuePath)) { var q = JsonUtility.FromJson<QueueConfig>(File.ReadAllText(QueuePath)); if (q != null && q.items != null) { NormalizeQueueAspects(q); queueConfig = q; } } } catch (Exception e) { Debug.LogWarning(e.Message); } }
    private void ExitQueue() { if (queueActive) videoPlayer.isLooping = previousLoop; queueActive = false; queueIndex = -1; }
    private bool StartQueue(int index, int direction) {
        if (queueConfig.items.Length == 0) return false;
        for (int n = 0; n < queueConfig.items.Length; n++, index += direction) {
            if (index < 0 || index >= queueConfig.items.Length) { if (!queueConfig.loop) return false; index = direction > 0 ? 0 : queueConfig.items.Length - 1; }
            string name = queueConfig.items[index];
            if (!ValidVideo(name) || !File.Exists(Path.Combine(videoPath, name))) continue;
            if (!queueActive) previousLoop = videoPlayer.isLooping;
            queueActive = true; queueIndex = index; videoPlayer.isLooping = false;
            SetVideoAspectRatio(queueConfig.aspects[index], false);
            SelectVideo(name, true); return true;
        }
        return false;
    }
    private void PlayAutoVideo()
    {
        if (customTimeline != null && customTimeline.Enabled) return;
        if (videoPlayer != null && queueConfig.auto)
            StartQueue(0, 1);
    }

    private void SelectVideo(string name, bool play)
    {
        if (!ValidVideo(name) ||
            !File.Exists(Path.Combine(videoPath, name)))
        {
            throw new IOException("Video not found");
        }

        videoPlayer.Stop();

        current = name;
        playWhenReady = play;

        // เพิ่มใหม่
        if (play)
            coverImageManager.BeginVideo();
        else
            coverImageManager.Idle(true);

        videoPlayer.url = new Uri(
            Path.Combine(videoPath, name)
        ).AbsoluteUri;

        videoPlayer.Prepare();
    }
    private void ApplyAudio()
    {
        customTimeline?.SetAudio(volume, mute);
        bool effectiveMute = mute || (customTimeline != null && customTimeline.CurrentMuted);
        if (videoPlayer.audioOutputMode == VideoAudioOutputMode.Direct)
        {
            for (ushort i = 0; i < videoPlayer.controlledAudioTrackCount; i++) { videoPlayer.SetDirectAudioVolume(i, volume); videoPlayer.SetDirectAudioMute(i, effectiveMute); }
        }
        else if (videoPlayer.audioOutputMode == VideoAudioOutputMode.AudioSource)
        {
            for (ushort i = 0; i < videoPlayer.controlledAudioTrackCount; i++) { var a = videoPlayer.GetTargetAudioSource(i); if (a != null) { a.volume = volume; a.mute = effectiveMute; } }
        }
    }
    private void ExecuteVideo(VideoJob j)
    {
        videoError = "";
        if (videoPlayer == null) throw new InvalidOperationException("Assign VideoPlayer in Inspector");
        if (j.action != null && j.action.StartsWith("custom-")) {
            if (customTimeline == null) throw new IOException("Custom timeline unavailable");
            try { if (j.action == "custom-save" && j.custom != null && j.custom.enabled && !customTimeline.Enabled) ExitQueue(); customTimeline.Command(j.action, j.custom, j.index, j.value); }
            catch (Exception e) { customTimeline.Error = e.Message; }
            customState = customTimeline.State(); return;
        }
        if (customTimeline != null && customTimeline.Enabled && j.action != "volume" && j.action != "mute" && j.action != "queue-save" && j.action != "delete") throw new IOException("Switch to Standard mode first");
        switch (j.action)
        {
            case "aspect": SetVideoAspectRatio(j.name, true); break;
            case "queue-save":
                if (j.queue == null || j.queue.items == null || j.queue.items.Length > 200) throw new IOException("Invalid queue");
                foreach (string item in j.queue.items) if (!ValidVideo(item) || !File.Exists(Path.Combine(videoPath,item))) throw new IOException("Video not found: " + item);
                if (queueActive && !System.Linq.Enumerable.SequenceEqual(queueConfig.items, j.queue.items)) throw new IOException("Stop queue before editing order");
                NormalizeQueueAspects(j.queue);
                if (queueActive && !System.Linq.Enumerable.SequenceEqual(queueConfig.aspects, j.queue.aspects)) throw new IOException("Stop queue before editing aspect");
                File.WriteAllText(QueuePath, JsonUtility.ToJson(j.queue,true)); queueConfig = j.queue; break;
            case "queue-play": if (!StartQueue(j.index,1)) throw new IOException("No playable queue item"); break;
            case "queue-next": if (!StartQueue(queueActive ? queueIndex+1 : 0,1)) throw new IOException("End of queue"); break;
            case "queue-prev": if (!StartQueue(queueActive ? queueIndex-1 : 0,-1)) throw new IOException("Start of queue"); break;
            case "select": ExitQueue(); SelectVideo(j.name, false); break;
            case "play":
                if (current == "") throw new IOException("Select video first");

                coverImageManager.BeginVideo();

                playWhenReady = true;

                if (videoPlayer.isPrepared)
                    videoPlayer.Play();
                else
                    videoPlayer.Prepare();

                break;
            case "pause": playWhenReady = false; videoPlayer.Pause(); break;
            case "stop":
                ExitQueue();

                playWhenReady = false;

                videoPlayer.Stop();

                coverImageManager.EndVideo();

                break;
            case "seek": if (videoPlayer.isPrepared && videoPlayer.canSetTime && !float.IsNaN(j.value) && !float.IsInfinity(j.value)) videoPlayer.time = Math.Max(0, Math.Min(videoPlayer.length, j.value)); break;
            case "loop": if (!queueActive) videoPlayer.isLooping = j.enabled; break;
            case "volume": if (!float.IsNaN(j.value) && !float.IsInfinity(j.value)) { volume = Mathf.Clamp01(j.value); ApplyAudio(); } break;
            case "mute": mute = j.enabled; ApplyAudio(); break;
            case "auto": if (j.enabled && (!ValidVideo(j.name) || !File.Exists(Path.Combine(videoPath, j.name)))) throw new IOException("Video not found"); autoFile = j.enabled ? j.name : ""; File.WriteAllText(configPath, autoFile); break;
            case "delete": if (!ValidVideo(j.name)) throw new IOException("Invalid filename"); customTimeline?.StopIfCurrent("video", j.name); if (string.Equals(j.name, current, StringComparison.OrdinalIgnoreCase)) { playWhenReady = false; videoPlayer.Stop(); videoPlayer.url = ""; current = ""; } File.Delete(Path.Combine(videoPath, j.name)); customTimeline?.PruneMissing(); if (j.name == autoFile) { autoFile = ""; File.WriteAllText(configPath, autoFile); } break;
            default: throw new IOException("Unknown command");
        }
    }
    private void PublishVideo()
    {
        var v = videoPlayer;
        videoState = JsonUtility.ToJson(new Playback { queue = queueConfig, queueActive = queueActive, queueIndex = queueIndex, aspectMode = videoAspectMode, name = current, autoFile = autoFile, error = videoError, status = v == null ? "Not assigned" : v.isPlaying ? "Playing" : v.isPaused ? "Paused" : v.isPrepared ? "Ready" : playWhenReady ? "Preparing" : "Stopped", time = v != null && v.isPrepared ? v.time : 0, duration = v != null && v.isPrepared ? v.length : 0, seekable = v != null && v.isPrepared && v.canSetTime, volume = volume, mute = mute, loop = v != null && v.isLooping });
    }

    private void UpdateWarpState()
    {
        var states = new string[ProjectionManager.MaxOutputs];
        for (int i = 0; i < ProjectionManager.MaxOutputs; i++) {
            var w = Warp(i);
            states[i] = w == null ? "{}" : JsonUtility.ToJson(new WarpState { columns = w.columns, rows = w.rows, points = w.controlPoints, resizeId = resizeIds[i] });
        }
        warpStates = states;
    }

    private void SendResponse(
        HttpListenerContext context,
        string content,
        string contentType,
        int statusCode = 200)
    {
        byte[] buffer = Encoding.UTF8.GetBytes(content);

        context.Response.StatusCode = statusCode;
        context.Response.ContentType =
            contentType + "; charset=utf-8";

        context.Response.Headers["Cache-Control"] =
            "no-store";

        context.Response.ContentLength64 =
            buffer.Length;

        try
        {
            context.Response.OutputStream.Write(
                buffer, 0, buffer.Length
            );
        }
        finally
        {
            context.Response.Close();
        }
    }

    private void StopServer()
    {
        running = false;

        if (listener != null)
        {
            listener.Close();
        }

        if (serverThread != null &&
            serverThread.IsAlive)
        {
            serverThread.Join(500);
        }
    }

    void LateUpdate()
    {
        coverImageManager?.Tick();
    }

    void OnDestroy()
    {
        StopServer();
        lidar?.Dispose();
        customTimeline?.Dispose();
        if (coverImageManager != null)
        {
            coverImageManager.OnCoverFinished -= PlayAutoVideo;
            coverImageManager.Dispose();
        }
    }

    void OnApplicationQuit()
    {
        StopServer();
    }
}


// Cover image controller (owned by UnityHttpServer).
public class CoverImageManager
{
    [Serializable] public class Item { public string name; public float seconds = 10; public string aspect = "fit"; }
    [Serializable] public class Settings { public bool enabled = true, loop = true, returnToCover = true; public Item[] items = new Item[0]; }
    public RenderTexture targetTexture;
    public string Folder { get; private set; }
    public volatile string ConfigJson = "{}";
    public volatile string StatusJson = "{}";
    [Serializable] class State { public string mode, name; }
    Settings config = new Settings();
    string configPath, mode = "Black", shown = "";
    Texture2D image;
    string currentAspect = "fit";
    int index;
    float next;
    bool initialized, returnAllowed = true;
    public event Action OnCoverFinished;
    private bool coverFinished = false;
    public bool HasCover =>
    config.enabled &&
    config.items != null &&
    config.items.Length > 0;

    public static bool ValidName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 180 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains("/") || name.Contains("\\") || name.Contains(":")) return false;
        string ext = Path.GetExtension(name).ToLowerInvariant();
        return ext == ".jpg" || ext == ".jpeg" || ext == ".png";
    }
    public void Init(VideoPlayer player)
    {
        if (targetTexture == null && player != null) targetTexture = player.targetTexture;
#if UNITY_ANDROID && !UNITY_EDITOR
        Folder = Path.Combine(Application.persistentDataPath, "cover");
#else
        Folder = Path.Combine(Application.streamingAssetsPath, "cover");
#endif
        Directory.CreateDirectory(Folder);
        configPath = Path.Combine(Application.persistentDataPath, "cover-config.json");
        try { if (File.Exists(configPath)) config = Parse(File.ReadAllText(configPath)); } catch (Exception e) { Debug.LogWarning(e.Message); }
        initialized = true; Publish(); Idle(true);
    }
    Settings Parse(string json)
    {
        var s = JsonUtility.FromJson<Settings>(json);
        if (s == null || s.items == null || s.items.Length > 200) throw new IOException("Invalid cover settings");
        foreach (var item in s.items)
        {
            if (item == null || !ValidName(item.name) || float.IsNaN(item.seconds) || float.IsInfinity(item.seconds)) throw new IOException("Invalid cover item");
            item.seconds = Mathf.Clamp(item.seconds, 1, 86400);
            item.aspect = item.aspect == "fill" || item.aspect == "stretch" ? item.aspect : "fit";
        }
        return s;
    }
    public void Save(string json)
    {
        var s = Parse(json);
        File.WriteAllText(configPath, JsonUtility.ToJson(s, true)); config = s; Publish();
        if (mode != "Video" && mode != "Custom") Idle(returnAllowed);
    }
    public void Delete(string name)
    {
        if (!ValidName(name)) throw new IOException("Invalid image name");
        File.Delete(Path.Combine(Folder, name));
        config.items = Array.FindAll(config.items, x => x.name != name);
        Save(JsonUtility.ToJson(config));
    }
    void Publish()
    {
        ConfigJson = JsonUtility.ToJson(config);
        StatusJson = JsonUtility.ToJson(new State { mode = mode, name = shown });
    }
    public bool ShowCustom(string name, string aspect)
    {
        BeginVideo();
        if (!ValidName(name)) return false;
        try {
            image = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            if (!image.LoadImage(File.ReadAllBytes(Path.Combine(Folder, name)))) { ReleaseImage(); return false; }
            currentAspect = aspect; shown = name; mode = "Custom"; Publish(); return true;
        } catch { ReleaseImage(); return false; }
    }
    public void BeginVideo() { mode = "Video"; shown = ""; ReleaseImage(); Publish(); }
    public void EndVideo() { Idle(config.returnToCover); }
    public void Idle(bool allow)
    {
        coverFinished = false;

        returnAllowed = allow;
        index = 0;

        ReleaseImage();

        shown = "";

        mode = allow && config.enabled &&
            config.items.Length > 0
            ? "Cover"
            : "Black";

        if (mode == "Cover")
        {
            ShowNext();
        }
        else
        {
            Clear();
            Publish();
        }
    }
    void ReleaseImage()
    {
        if (image != null) UnityEngine.Object.Destroy(image);
        image = null;
    }
    void Clear()
    {
        if (targetTexture == null) return;
        var old = RenderTexture.active; try { RenderTexture.active = targetTexture; GL.Clear(true, true, Color.black); } finally { RenderTexture.active = old; }
    }
    void ShowNext()
    {
        ReleaseImage(); shown = "";
        while (index < config.items.Length)
        {
            var item = config.items[index++];
            try
            {
                var path = Path.Combine(Folder, item.name);
                if (!File.Exists(path)) continue;
                image = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                if (!image.LoadImage(File.ReadAllBytes(path))) { ReleaseImage(); continue; }
                currentAspect = item.aspect; shown = item.name; next = Time.unscaledTime + item.seconds; Publish(); return;
            }
            catch (Exception e) { ReleaseImage(); Debug.LogWarning(e.Message); }
        }
        mode = "Black"; Clear(); Publish();
    }
    public void Tick()
    {
        if (!initialized || mode == "Video") return;
        if (mode == "Cover" && Time.unscaledTime >= next)
        {
            if (index < config.items.Length)
            {
                ShowNext();
            }
            else if (config.loop)
            {
                index = 0;
                coverFinished = false;

                ShowNext();
            }
            else if (!coverFinished)
            {
                coverFinished = true;

                OnCoverFinished?.Invoke();

                if (mode == "Video")
                    return;
            }
        }
        if ((mode == "Cover" || mode == "Custom") && image != null && targetTexture != null)
        {
            float tw = targetTexture.width, th = targetTexture.height;
            float w = tw, h = th;
            if (currentAspect != "stretch")
            {
                float sx = tw / image.width, sy = th / image.height;
                float scale = currentAspect == "fill" ? Mathf.Max(sx, sy) : Mathf.Min(sx, sy);
                w = image.width * scale;
                h = image.height * scale;
            }
            Clear();
            var old = RenderTexture.active;
            try
            {
                RenderTexture.active = targetTexture; GL.PushMatrix();
                try
                {
                    GL.LoadPixelMatrix(0, targetTexture.width, targetTexture.height, 0);
                    Graphics.DrawTexture(new Rect((targetTexture.width - w) / 2, (targetTexture.height - h) / 2, w, h), image);
                }
                finally { GL.PopMatrix(); }
            }
            finally { RenderTexture.active = old; }
        }
        else if (mode == "Black") Clear();
    }
    public void Dispose() { ReleaseImage(); }
}
