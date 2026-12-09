using System;
using System.IO;
using UnityEngine;
using UnityEngine.Video;

public class CoverImageManager : MonoBehaviour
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
        if (image != null) Destroy(image);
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
    void LateUpdate()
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
    void OnDestroy() { ReleaseImage(); }
}
