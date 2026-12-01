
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
