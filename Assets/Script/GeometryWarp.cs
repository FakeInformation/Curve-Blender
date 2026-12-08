using System;
using System.IO;
using UnityEngine;

[RequireComponent(typeof(MeshFilter))]
[RequireComponent(typeof(MeshRenderer))]
public class GeometryWarp : MonoBehaviour
{
    [Header("Control Grid")]
    [Range(2, 17)]
    public int columns = 5;

    [Range(2, 17)]
    public int rows = 5;

    [Header("Render Mesh")]
    [Range(1, 128)]
    public int resolutionX = 64;

    [Range(1, 128)]
    public int resolutionY = 64;

    [Header("Output Size (Pixels)")]
    [Min(1)]
    public int outputWidth = 1920;

    [Min(1)]
    public int outputHeight = 1080;

    [Min(1f)]
    public float pixelsPerUnit = 120f;

    public float width => outputWidth / Mathf.Max(1f, pixelsPerUnit);

    public float height => outputHeight / Mathf.Max(1f, pixelsPerUnit);

    [Header("Normalized Control Points")]
    public Vector2[] controlPoints;

    private Mesh mesh;
    private Vector3[] vertices;
    private Vector2[] uvs;
    private int[] triangles;
    private bool dirty;

    [Header("Auto Save")]
    public bool autoSave = true;

    [Min(0.1f)]
    public float autoSaveDelay = 0.5f;

    private bool savePending;
    private float saveTime;

    [Range(1, 8)] public int projectorId = 1;

    private string SavePath => Path.Combine(
        Application.persistentDataPath,
        projectorId == 1 ? "geometry-warp.json" : $"geometry-warp-{projectorId}.json"
    );

    [Serializable]
    private class GeometryWarpConfig
    {
        public int columns;
        public int rows;

        public int resolutionX;
        public int resolutionY;

        public int outputWidth;
        public int outputHeight;
        public float pixelsPerUnit;

        public Vector2[] controlPoints;
    }

    void Awake()
    {
        Initialize();

        LoadGeometryWarp();
    }

    void LateUpdate()
    {
        if (dirty)
        {
            UpdateMesh();
            dirty = false;

            ScheduleWarpSave();
        }

        if (autoSave &&
            savePending &&
            Time.unscaledTime >= saveTime)
        {
            SaveGeometryWarp();

            saveTime = Time.unscaledTime + autoSaveDelay;
        }
    }

    public void Initialize()
    {
        if (mesh != null)
            Destroy(mesh);

        mesh = new Mesh();
        mesh.name = "Geometry Warp Mesh";
        mesh.MarkDynamic();

        GetComponent<MeshFilter>().sharedMesh = mesh;

        ResetControlPoints();
        BuildMesh();
    }

    public void ResetControlPoints()
    {
        controlPoints = new Vector2[columns * rows];

        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < columns; x++)
            {
                int index = y * columns + x;

                controlPoints[index] = new Vector2(
                    x / (float)(columns - 1),
                    y / (float)(rows - 1)
                );
            }
        }

        dirty = true;
    }

    public void SaveGeometryWarp()
    {
        try
        {
            GeometryWarpConfig config = new GeometryWarpConfig
            {
                columns = columns,
                rows = rows,

                resolutionX = resolutionX,
                resolutionY = resolutionY,

                outputWidth = outputWidth,
                outputHeight = outputHeight,
                pixelsPerUnit = pixelsPerUnit,

                controlPoints = controlPoints
            };

            string json = JsonUtility.ToJson(config, true);

            Directory.CreateDirectory(
                Application.persistentDataPath
            );

            File.WriteAllText(SavePath, json);

            savePending = false;

            Debug.Log("Geometry Warp saved: " + SavePath);
        }
        catch (Exception e)
        {
            Debug.LogError(
                "Save Geometry Warp failed: " + e.Message
            );
        }
    }

    public bool LoadGeometryWarp()
    {
        try
        {
            if (!File.Exists(SavePath))
                return false;

            string json = File.ReadAllText(SavePath);

            GeometryWarpConfig config =
                JsonUtility.FromJson<GeometryWarpConfig>(json);

            if (config == null ||
                config.columns < 2 ||
                config.columns > 17 ||
                config.rows < 2 ||
                config.rows > 17 ||
                config.resolutionX < 1 ||
                config.resolutionX > 128 ||
                config.resolutionY < 1 ||
                config.resolutionY > 128 ||
                config.outputWidth <= 0 ||
                config.outputHeight <= 0 ||
                config.pixelsPerUnit < 1f ||
                float.IsNaN(config.pixelsPerUnit) ||
                float.IsInfinity(config.pixelsPerUnit) ||
                config.controlPoints == null ||
                config.controlPoints.Length !=
                    config.columns * config.rows)
            {
                return false;
            }

            foreach (Vector2 p in config.controlPoints)
            {
                if (float.IsNaN(p.x) ||
                    float.IsNaN(p.y) ||
                    float.IsInfinity(p.x) ||
                    float.IsInfinity(p.y))
                {
                    return false;
                }
            }

            columns = config.columns;
            rows = config.rows;

            resolutionX = config.resolutionX;
            resolutionY = config.resolutionY;

            outputWidth = config.outputWidth;
            outputHeight = config.outputHeight;
            pixelsPerUnit = config.pixelsPerUnit;

            controlPoints = config.controlPoints;

            BuildMesh();

            savePending = false;

            Debug.Log("Geometry Warp loaded: " + SavePath);

            return true;
        }
        catch (Exception e)
        {
            Debug.LogWarning(
                "Load Geometry Warp failed: " + e.Message
            );

            return false;
        }
    }

    public void ScheduleWarpSave()
    {
        if (!autoSave)
            return;

        savePending = true;

        saveTime = Time.unscaledTime + autoSaveDelay;
    }

    public void SetOutputSize(int pixelWidth, int pixelHeight)
    {
        outputWidth = Mathf.Max(1, pixelWidth);
        outputHeight = Mathf.Max(1, pixelHeight);

        dirty = true;
    }

    public void ResizeGrid(int newColumns, int newRows, bool preserve = true)
    {
        newColumns = Mathf.Clamp(newColumns, 2, 17);
        newRows = Mathf.Clamp(newRows, 2, 17);

        if (newColumns == columns && newRows == rows)
            return;

        var next = new Vector2[newColumns * newRows];

        bool canPreserve = preserve &&
            columns >= 2 && rows >= 2 &&
            controlPoints != null &&
            controlPoints.Length == columns * rows;

        for (int y = 0; y < newRows; y++)
            for (int x = 0; x < newColumns; x++)
            {
                float u = x / (float)(newColumns - 1);
                float v = y / (float)(newRows - 1);

                Vector2 p = canPreserve
                    ? SampleSurface(u, v)
                    : new Vector2(u, v);

                next[y * newColumns + x] = new Vector2(
                    Mathf.Clamp(p.x, -0.5f, 1.5f),
                    Mathf.Clamp(p.y, -0.5f, 1.5f)
                );
            }

        columns = newColumns;
        rows = newRows;
        controlPoints = next;

        dirty = true;
    }

    private void BuildMesh()
    {
        mesh.Clear();
        int stride = resolutionX + 1;
        int count = stride * (resolutionY + 1);

        vertices = new Vector3[count];
        uvs = new Vector2[count];

        triangles = new int[
            resolutionX * resolutionY * 6
        ];

        int t = 0;

        for (int y = 0; y <= resolutionY; y++)
        {
            for (int x = 0; x <= resolutionX; x++)
            {
                int i = y * stride + x;

                uvs[i] = new Vector2(
                    x / (float)resolutionX,
                    y / (float)resolutionY
                );

                if (x < resolutionX &&
                    y < resolutionY)
                {
                    triangles[t++] = i;
                    triangles[t++] = i + stride;
                    triangles[t++] = i + 1;

                    triangles[t++] = i + 1;
                    triangles[t++] = i + stride;
                    triangles[t++] = i + stride + 1;
                }
            }
        }

        UpdateMesh();

        mesh.uv = uvs;
        mesh.triangles = triangles;
        mesh.RecalculateBounds();

        dirty = false;
    }

    public void SetControlPoint(int index, float x, float y)
    {
        if (controlPoints == null ||
            index < 0 ||
            index >= controlPoints.Length)
            return;

        if (float.IsNaN(x) || float.IsInfinity(x) ||
            float.IsNaN(y) || float.IsInfinity(y))
            return;

        controlPoints[index] = new Vector2(x, y);
        dirty = true;
    }

    private void UpdateMesh()
    {
        if (mesh == null || vertices == null)
            return;

        for (int i = 0; i < vertices.Length; i++)
        {
            Vector2 p = SampleSurface(
                uvs[i].x,
                uvs[i].y
            );

            vertices[i] = new Vector3(
                (p.x - 0.5f) * width,
                (p.y - 0.5f) * height,
                0f
            );
        }

        mesh.vertices = vertices;
        mesh.RecalculateBounds();
    }

    private Vector2 SampleSurface(float u, float v)
    {
        float gx = u * (columns - 1);
        float gy = v * (rows - 1);

        int ix = Mathf.Min(
            Mathf.FloorToInt(gx), columns - 2
        );

        int iy = Mathf.Min(
            Mathf.FloorToInt(gy), rows - 2
        );

        float tx = gx - ix;
        float ty = gy - iy;

        Vector2 a = SampleRow(ix, iy - 1, tx);
        Vector2 b = SampleRow(ix, iy, tx);
        Vector2 c = SampleRow(ix, iy + 1, tx);
        Vector2 d = SampleRow(ix, iy + 2, tx);

        return CatmullRom(a, b, c, d, ty);
    }

    private Vector2 SampleRow(int x, int y, float t)
    {
        return CatmullRom(
            GetPoint(x - 1, y),
            GetPoint(x, y),
            GetPoint(x + 1, y),
            GetPoint(x + 2, y),
            t
        );
    }

    private Vector2 GetPoint(int x, int y)
    {
        if (x < 0)
            return 2f * GetPoint(0, y)
                - GetPoint(1, y);

        if (x >= columns)
            return 2f * GetPoint(columns - 1, y)
                - GetPoint(columns - 2, y);

        if (y < 0)
            return 2f * GetPoint(x, 0)
                - GetPoint(x, 1);

        if (y >= rows)
            return 2f * GetPoint(x, rows - 1)
                - GetPoint(x, rows - 2);

        return controlPoints[y * columns + x];
    }

    private static Vector2 CatmullRom(Vector2 a, Vector2 b, Vector2 c, Vector2 d, float t)
    {
        float t2 = t * t;
        float t3 = t2 * t;

        return 0.5f * (
            2f * b +
            (-a + c) * t +
            (2f * a - 5f * b + 4f * c - d) * t2 +
            (-a + 3f * b - 3f * c + d) * t3
        );
    }

    [ContextMenu("Apply Test Curve")]
    public void ApplyTestCurve()
    {
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < columns; x++)
            {
                float u = x / (float)(columns - 1);
                float v = y / (float)(rows - 1);

                float curve = Mathf.Sin(u * Mathf.PI);

                float warpedY =
                    v + (1f - 2f * v) * curve * 0.15f;

                SetControlPoint(
                    y * columns + x,
                    u,
                    warpedY
                );
            }
        }
    }

    [ContextMenu("Reset Warp")]
    public void ResetWarp()
    {
        ResetControlPoints();
    }

    void OnApplicationQuit()
    {
        if (autoSave)
        {
            SaveGeometryWarp();
        }
    }

    void OnDestroy()
    {
        if (mesh != null)
            Destroy(mesh);
    }
}

