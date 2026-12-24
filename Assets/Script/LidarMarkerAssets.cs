using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using UnityEngine;

namespace LidarA1
{
    // File operations are safe on the HTTP worker; no scene objects are touched here.
    internal sealed class LidarMarkerAssets
    {
        internal const long MaxModelBytes = 50L * 1024 * 1024;
        internal const long MaxImageBytes = 20L * 1024 * 1024;
        internal readonly string CoverFolder, ModelFolder;
        [Serializable] sealed class ListReply { public string[] files; }
        [Serializable] sealed class Resource { public string uri; }
        [Serializable] sealed class GlbJson { public Resource[] buffers, images; }

        internal LidarMarkerAssets(string root)
        {
            CoverFolder = Path.Combine(root, "cover");
            ModelFolder = Path.Combine(root, "model");
            try { Directory.CreateDirectory(ModelFolder); } catch (IOException) {} catch (UnauthorizedAccessException) {}
        }

        static bool SafeName(string name)
        {
            return !string.IsNullOrWhiteSpace(name) && name.Length <= 180 &&
                name == Path.GetFileName(name) && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
                !name.Contains("/") && !name.Contains("\\") && !name.Contains(":") &&
                !name.StartsWith(".") && name == name.Trim();
        }
        internal static bool IsModel(string name) =>
            SafeName(name) && string.Equals(Path.GetExtension(name), ".glb", StringComparison.OrdinalIgnoreCase);
        internal static bool IsImage(string name)
        {
            if (!SafeName(name)) return false;
            var ext = Path.GetExtension(name).ToLowerInvariant();
            return ext == ".png" || ext == ".jpg" || ext == ".jpeg";
        }
        internal string Resolve(string type, string name)
        {
            if (type == "image" && IsImage(name)) return Path.Combine(CoverFolder, name);
            if (type == "model" && IsModel(name)) return Path.Combine(ModelFolder, name);
            throw new IOException("Invalid marker asset name");
        }
        internal static void CheckGlb(byte[] data)
        {
            if (data == null || data.Length < 24 || data.Length > MaxModelBytes ||
                BitConverter.ToUInt32(data, 0) != 0x46546C67 ||
                BitConverter.ToUInt32(data, 4) != 2 ||
                BitConverter.ToUInt32(data, 8) != data.Length)
                throw new IOException("Expected a valid GLB 2.0 file");
            var length = BitConverter.ToUInt32(data, 12);
            if (length == 0 || length > data.Length - 20 || length % 4 != 0 ||
                BitConverter.ToUInt32(data, 16) != 0x4E4F534A)
                throw new IOException("Invalid GLB JSON chunk");
            // GLB must be self-contained; external resource files/URLs are not accepted.
            var json = Encoding.UTF8.GetString(data, 20, (int)length).TrimEnd('\0', ' ');
            var doc = JsonUtility.FromJson<GlbJson>(json);
            if (doc == null) throw new IOException("Invalid GLB JSON");
            foreach (var list in new[] { doc.buffers, doc.images })
            {
                if (list == null) continue;
                foreach (var item in list)
                    if (item != null && !string.IsNullOrEmpty(item.uri))
                        throw new IOException("Embed all GLB textures and buffers; external URI not supported");
            }
            int offset = 20 + (int)length;
            while (offset < data.Length) {
                if (data.Length - offset < 8) throw new IOException("Invalid GLB chunk");
                uint chunk = BitConverter.ToUInt32(data, offset);
                if (chunk % 4 != 0 || chunk > data.Length - offset - 8) throw new IOException("Invalid GLB chunk length");
                offset += 8 + (int)chunk;
            }
        }
        internal void CheckExists(string type, string name)
        {
            var info = new FileInfo(Resolve(type, name));
            if (!info.Exists || info.Length <= 0 || info.Length > (type == "model" ? MaxModelBytes : MaxImageBytes) ||
                (info.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Marker asset is missing or exceeds the file limit");
        }
        internal byte[] Read(string type, string name)
        {
            CheckExists(type, name);
            var bytes = File.ReadAllBytes(Resolve(type, name));
            if (bytes.Length > (type == "model" ? MaxModelBytes : MaxImageBytes)) throw new IOException("Marker asset exceeds the file limit");
            if (type == "model") CheckGlb(bytes);
            return bytes;
        }
        internal string ListJson()
        {
            var files = new List<string>();
            foreach (var path in Directory.Exists(ModelFolder) ? Directory.GetFiles(ModelFolder) : Array.Empty<string>()) {
                var info = new FileInfo(path);
                if (IsModel(info.Name) && info.Length > 0 && info.Length <= MaxModelBytes &&
                    (info.Attributes & FileAttributes.ReparsePoint) == 0) files.Add(info.Name);
            }
            files.Sort(StringComparer.OrdinalIgnoreCase);
            return JsonUtility.ToJson(new ListReply { files = files.ToArray() });
        }
        internal void Delete(string name)
        {
            if (!IsModel(name)) throw new IOException("Invalid model name");
            File.Delete(Resolve("model", name));
        }

        static void Reply(HttpListenerContext c, int status, string type, byte[] bytes)
        {
            c.Response.StatusCode = status; c.Response.ContentType = type;
            c.Response.Headers["Cache-Control"] = "no-store";
            c.Response.ContentLength64 = bytes.Length;
            try { c.Response.OutputStream.Write(bytes, 0, bytes.Length); }
            finally { c.Response.Close(); }
        }
        static void Reply(HttpListenerContext c, int status, string text, string type = "text/plain") =>
            Reply(c, status, type, Encoding.UTF8.GetBytes(text ?? ""));
        internal bool Handle(HttpListenerContext c, string path, string method, string state, byte[] preview)
        {
            if (!path.StartsWith("/api/lidar/marker/", StringComparison.Ordinal)) return false;
            try {
                if (method == "GET" && path == "/api/lidar/marker/state") {
                    Reply(c, 200, state, "application/json"); return true;
                }
                if (method == "GET" && path == "/api/lidar/marker/models") {
                    Reply(c, 200, ListJson(), "application/json"); return true;
                }
                if (method == "GET" && path == "/api/lidar/marker/preview") {
                    if (preview == null) Reply(c, 404, "Preview not ready");
                    else Reply(c, 200, "image/png", preview);
                    return true;
                }
                if (method == "POST" && path == "/api/lidar/marker/upload") {
                    string name = c.Request.QueryString["name"];
                    long size = c.Request.ContentLength64;
                    if (!IsModel(name) || size <= 0 || size > MaxModelBytes ||
                        c.Request.ContentType != "application/octet-stream") {
                        Reply(c, 400, "Select a GLB (max 50 MB)"); return true;
                    }
                    Directory.CreateDirectory(ModelFolder);
                    string target = Resolve("model", name);
                    if (File.Exists(target)) { Reply(c, 409, "File already exists"); return true; }
                    string tmp = Path.Combine(ModelFolder, Guid.NewGuid().ToString("N") + ".part");
                    try {
                        using (var stream = new FileStream(tmp, FileMode.CreateNew)) {
                            byte[] buffer = new byte[65536]; long total = 0; int count;
                            while ((count = c.Request.InputStream.Read(buffer, 0, buffer.Length)) > 0) {
                                total += count;
                                if (total > size) throw new IOException("Invalid upload size");
                                stream.Write(buffer, 0, count);
                            }
                            if (total != size) throw new IOException("Incomplete upload");
                        }
                        CheckGlb(File.ReadAllBytes(tmp));
                        File.Move(tmp, target);
                    } finally { if (File.Exists(tmp)) File.Delete(tmp); }
                    Reply(c, 201, "{\"ok\":true}", "application/json"); return true;
                }
                Reply(c, 404, "Not found");
            } catch (Exception e) {
                try { Reply(c, 400, e.Message); } catch { try { c.Response.Abort(); } catch {} }
            }
            return true;
        }
    }
}
