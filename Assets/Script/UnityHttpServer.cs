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
    public string host = "localhost";
    public int port = 8080;

    [Header("Geometry Warp")]
    public GeometryWarp geometryWarp;

    private HttpListener listener;
    private Thread serverThread;
    private volatile bool running;

    [Header("Video Storage")]
    public int maxUploadMB = 2048;
    private string videoPath;
    private long maxUploadBytes;
    private string htmlPath;
    private volatile string warpState = "{}";

    private readonly ConcurrentQueue<string> commands =
        new ConcurrentQueue<string>();

    [Serializable]
    public class WarpCommand
    {
        public string type;
        public int pointIndex;
        public float x;
        public float y;
    }

    [Serializable]
    public class WarpState
    {
        public int columns;
        public int rows;
        public Vector2[] points;
    }

    void Start()
    {
        Application.runInBackground = true;

        htmlPath = Path.Combine(
            Application.streamingAssetsPath,
            "Web",
            "index.html"
        );

        if (geometryWarp == null)
        {
            Debug.LogError("GeometryWarp is not assigned.");
            return;
        }

        videoPath = Path.Combine(Application.streamingAssetsPath, "video");
        maxUploadBytes = Math.Max(1, maxUploadMB) * 1024L * 1024L;
        try { Directory.CreateDirectory(videoPath); }
        catch (Exception e) { Debug.LogWarning("Video folder: " + e.Message); }
        UpdateWarpState();
        StartServer();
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

    private void HandleRequest(
        HttpListenerContext context)
    {
        string path = context.Request.Url.AbsolutePath;
        string method = context.Request.HttpMethod;

        if (method == "POST" && path == "/api/video/upload")
        {
            UploadVideo(context);
        }
        else if (method == "GET" && path == "/api/video/list")
        {
            var names = new System.Collections.Generic.List<string>();
            foreach (string file in Directory.GetFiles(videoPath))
                if (IsVideo(file)) names.Add(Path.GetFileName(file));
            names.Sort(StringComparer.OrdinalIgnoreCase);
            SendResponse(context, JsonUtility.ToJson(new VideoList { files = names.ToArray() }), "application/json");
        }
        else if (method == "GET" && path == "/")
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
        else if (method == "GET" &&
                 path == "/api/status")
        {
            SendResponse(
                context,
                "{\"status\":\"online\"}",
                "application/json"
            );
        }
        else if (method == "GET" &&
                 path == "/api/warp")
        {
            SendResponse(
                context,
                warpState,
                "application/json"
            );
        }
        else if (method == "GET" && (path.StartsWith("/css/") || path.StartsWith("/js/")))
        {
            string folder = path.StartsWith("/css/")
                ? "css"
                : "js";

            string name = path.Substring(folder.Length + 2);

            string ext = folder == "css"
                ? ".css"
                : ".js";

            if (string.IsNullOrEmpty(name) ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                name.Contains("/") ||
                name.Contains("\\") ||
                !name.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                SendResponse(context, "Not found", "text/plain", 404);
                return;
            }

            string filePath = Path.Combine(
                Path.GetDirectoryName(htmlPath),
                folder,
                name
            );

            if (!File.Exists(filePath))
            {
                SendResponse(
                    context,
                    "File not found",
                    "text/plain",
                    404
                );

                return;
            }

            string contentType = folder == "css"
                ? "text/css"
                : "application/javascript";

            SendResponse(
                context,
                File.ReadAllText(filePath),
                contentType
            );

            return;
        }
        else if (method == "POST" &&
                 path == "/api/warp/update")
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
        else if (method == "POST" &&
                 path == "/api/warp/reset")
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

    [Serializable]
    private class VideoList { public string[] files; }

    private static bool IsVideo(string name)
    {
        string ext = Path.GetExtension(name).ToLowerInvariant();
        return ext == ".mp4" || ext == ".mov" || ext == ".webm" || ext == ".m4v";
    }

    private void UploadVideo(HttpListenerContext context)
    {
        var request = context.Request;
        string name = request.QueryString["name"] ?? "";
        if (string.IsNullOrWhiteSpace(name) || name.Length > 180 ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.Contains("/") || name.Contains("\\") || name.Contains(":") ||
            !IsVideo(name))
        {
            SendResponse(context, "Invalid video filename", "text/plain", 400);
            return;
        }
        if (request.ContentType != "application/octet-stream")
        {
            SendResponse(context, "Binary upload required", "text/plain", 415);
            return;
        }
        long length = request.ContentLength64;
        if (length <= 0 || length > maxUploadBytes)
        {
            SendResponse(context, "Invalid file size or upload limit exceeded", "text/plain", 413);
            return;
        }
        string target = Path.Combine(videoPath, name);
        string temp = Path.Combine(videoPath, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            Directory.CreateDirectory(videoPath);
            if (File.Exists(target))
            {
                SendResponse(context, "Filename already exists", "text/plain", 409);
                return;
            }
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
            {
                byte[] buffer = new byte[65536];
                long received = 0;
                int count;
                while ((count = request.InputStream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    received += count;
                    if (received > length) throw new IOException("Invalid upload length");
                    output.Write(buffer, 0, count);
                }
                if (received != length) throw new IOException("Incomplete upload");
            }
            File.Move(temp, target);
            SendResponse(context, "Upload complete", "text/plain", 201);
        }
        catch (UnauthorizedAccessException)
        {
            SendResponse(context, "Video folder is not writable", "text/plain", 403);
        }
        catch (IOException)
        {
            SendResponse(context, "Unable to save video (disk, connection or filename error)", "text/plain", 500);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    void Update()
    {
        bool changed = false;
        int processed = 0;

        while (processed < 256 &&
               commands.TryDequeue(out string json))
        {
            processed++;

            try
            {
                WarpCommand cmd =
                    JsonUtility.FromJson<WarpCommand>(json);

                if (cmd == null || geometryWarp == null)
                    continue;

                switch (cmd.type)
                {
                    case "warp.update":

                        if (float.IsNaN(cmd.x) ||
                            float.IsNaN(cmd.y) ||
                            float.IsInfinity(cmd.x) ||
                            float.IsInfinity(cmd.y))
                            break;

                        geometryWarp.SetControlPoint(
                            cmd.pointIndex,
                            Mathf.Clamp(cmd.x, -0.5f, 1.5f),
                            Mathf.Clamp(cmd.y, -0.5f, 1.5f)
                        );

                        changed = true;
                        break;

                    case "warp.reset":

                        geometryWarp.ResetControlPoints();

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

    private void UpdateWarpState()
    {
        WarpState state = new WarpState
        {
            columns = geometryWarp.columns,
            rows = geometryWarp.rows,
            points = geometryWarp.controlPoints
        };

        warpState = JsonUtility.ToJson(state);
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

    void OnDestroy()
    {
        StopServer();
    }

    void OnApplicationQuit()
    {
        StopServer();
    }
}
