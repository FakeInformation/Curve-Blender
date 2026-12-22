using System;
using System.IO;
using UnityEngine;
using UnityEngine.Video;

public class ProjectionManager : MonoBehaviour {
    public const int MaxOutputs = 8;
    [Serializable] public class Output { public Camera camera; public GeometryWarp warp; }
    [Serializable] public class Settings { public int display; public float x,y,w=1,h=1,brightness=1,gamma=1; public bool flipX,flipY,blackout,test; public int blendMode; public float left,right,top,bottom,blendPower=1,blendGamma=1,red=1,green=1,blue=1,blackLevel; }
    [Serializable] public class Config { public int blendVersion=1; public int count=1; public bool simulation; public string mode="split"; public float overlap; public Settings[] outputs=DefaultSettings(); }
    static Settings[] DefaultSettings(){var a=new Settings[MaxOutputs];for(int i=0;i<a.Length;i++)a[i]=new Settings{display=i};return a;}
    static void Expand(Config c){if(c==null)return;var a=DefaultSettings();if(c.outputs!=null)Array.Copy(c.outputs,a,Math.Min(a.Length,c.outputs.Length));c.outputs=a;}
    [Serializable] class Job { public string action,id; public int index; public Config config; }
    [Serializable] class ScreenInfo { public int index,width,height; }
    [Serializable] class Snapshot { public Config config; public ScreenInfo[] displays; public int width,height,capacity; public string id,error; public int[] standbyDisplays; }
    public Output[] outputs=new Output[MaxOutputs];
    public Material template;
    public RenderTexture sourceTexture;
    public Config config=new Config();
    RenderTexture[] previews=new RenderTexture[MaxOutputs];
    byte[][] frames=new byte[MaxOutputs][];
    float nextPreview;
    byte[] emptyPreview;
    public byte[] Preview(int i) => i>=0&&i<MaxOutputs ? (System.Threading.Volatile.Read(ref frames[i]) ?? System.Threading.Volatile.Read(ref emptyPreview)) : null;
    void CapturePreviews(){
        if(!config.simulation||Time.unscaledTime<nextPreview)return;
        nextPreview=Time.unscaledTime+0.5f;
        for(int i=0;i<config.count;i++){
            if(previews[i]==null || !previews[i].IsCreated())continue;
            var old=RenderTexture.active; Texture2D image=null;
            try{RenderTexture.active=previews[i];image=new Texture2D(640,360,TextureFormat.RGB24,false);image.ReadPixels(new Rect(0,0,640,360),0,0);image.Apply();System.Threading.Volatile.Write(ref frames[i],image.EncodeToJPG(75));}
            catch(Exception e){Debug.LogWarning("Projection preview: " + e.Message);}
            finally{RenderTexture.active=old;if(image!=null)Destroy(image);}
        }
    }
    Material[] materials=new Material[MaxOutputs];
    float[] identifyUntil=new float[MaxOutputs];
    string id="",error="";
    VideoPlayer player;
    bool initialized;
    // Standby is keyed by physical display, not by logical projector slot.
    // A slot can be reassigned, and simulation redirects its camera to a texture.
    readonly bool[] managedDisplays = new bool[MaxOutputs];
    readonly Camera[] standbyCameras = new Camera[MaxOutputs];
    readonly int[] originalCullingMasks = new int[MaxOutputs];

    void UpdateStandbyCameras(bool[] usedDisplays) {
        for (int d = 0; d < MaxOutputs; d++) {
            bool standby = managedDisplays[d] && !usedDisplays[d] &&
                d < Display.displays.Length &&
                (d == 0 || Display.displays[d].active);
            Camera cam = standbyCameras[d];
            if (!standby) {
                if (cam != null) cam.enabled = false;
                continue;
            }
            if (cam == null) {
                var go = new GameObject("Projection Standby Display " + (d + 1));
                go.transform.SetParent(transform, false);
                cam = go.AddComponent<Camera>();
                cam.enabled = false;
                standbyCameras[d] = cam;
            }
            // Render a full black frame continuously. No scene objects, no texture
            // target, and no change to the projection camera's culling mask.
            cam.targetTexture = null;
            cam.targetDisplay = d;
            cam.rect = new Rect(0f, 0f, 1f, 1f);
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = Color.black;
            cam.cullingMask = 0;
            cam.depth = 10000f;
            cam.allowHDR = false;
            cam.allowMSAA = false;
            cam.useOcclusionCulling = false;
            cam.enabled = true;
        }
    }

    int[] StandbyDisplays() {
        var list = new System.Collections.Generic.List<int>();
        for (int d = 0; d < MaxOutputs; d++)
            if (standbyCameras[d] != null && standbyCameras[d].enabled)
                list.Add(d);
        return list.ToArray();
    }

    string SavePath => Path.Combine(Application.persistentDataPath,"projection-config.json");
    public GeometryWarp GetWarp(int i) => i>=0 && i<outputs.Length && outputs[i]!=null ? outputs[i].warp : null;
    public void Initialize(VideoPlayer vp) {
        if(initialized)return;
        player=vp;
        Expand(config);
        if(outputs==null)outputs=new Output[MaxOutputs];
        Array.Resize(ref outputs,MaxOutputs);
        for (int i = 0; i < MaxOutputs; i++) {
            if (outputs[i] != null && outputs[i].camera != null)
                originalCullingMasks[i] = outputs[i].camera.cullingMask;
        }
        if(sourceTexture==null && vp!=null)sourceTexture=vp.targetTexture;
        if(sourceTexture==null || template==null) { error="Assign source texture and material"; Debug.LogError(error); return; }
        if(vp!=null){vp.renderMode=VideoRenderMode.RenderTexture;vp.targetTexture=sourceTexture;}
        for(int i=0;i<MaxOutputs;i++){var w=GetWarp(i); if(w==null)continue; materials[i]=new Material(template); materials[i].mainTexture=sourceTexture; w.GetComponent<MeshRenderer>().sharedMaterial=materials[i];}
        try { if(File.Exists(SavePath)){var c=JsonUtility.FromJson<Config>(File.ReadAllText(SavePath));Expand(c);if(!File.ReadAllText(SavePath).Contains("\"blendVersion\"")){foreach(var o in c.outputs){if(o==null)continue;o.blendPower=o.blendGamma=o.red=o.green=o.blue=1;}}if(Valid(c,false))config=c;} } catch(Exception e){Debug.LogWarning(e.Message);}
        // Create a valid fallback JPEG on Unity's main thread.
        var blank = new Texture2D(640, 360, TextureFormat.RGB24, false);
        try {
            var pixels = new Color32[640 * 360];
            for (int n = 0; n < pixels.Length; n++) pixels[n] = new Color32(0, 0, 0, 255);
            blank.SetPixels32(pixels);
            blank.Apply();
            System.Threading.Volatile.Write(ref emptyPreview, blank.EncodeToJPG(75));
        } finally { Destroy(blank); }
        initialized=true;
        if(!Valid(config,true)){config.simulation=true;config.count=1;error="Saved outputs unavailable; using simulation";}
        Apply();
    }
    bool Finite(float f)=>!float.IsNaN(f)&&!float.IsInfinity(f);
    bool Valid(Config c,bool connected){
        if(c==null||c.count<1||c.count>MaxOutputs||c.outputs==null||c.outputs.Length!=MaxOutputs||!Finite(c.overlap)||c.overlap<0||c.overlap>0.2f||(c.mode!="split"&&c.mode!="mirror"&&c.mode!="custom"))return false;
        for(int i=0;i<MaxOutputs;i++){var s=c.outputs[i];if(s==null||!Finite(s.x)||!Finite(s.y)||!Finite(s.w)||!Finite(s.h)||!Finite(s.brightness)||!Finite(s.gamma)||s.x<0||s.y<0||s.w<=0||s.h<=0||s.x+s.w>1.00001f||s.y+s.h>1.00001f||s.display<0)return false;
        if(s.blendMode<0||s.blendMode>2||!Finite(s.left)||!Finite(s.right)||!Finite(s.top)||!Finite(s.bottom)||!Finite(s.blendPower)||!Finite(s.blendGamma)||!Finite(s.red)||!Finite(s.green)||!Finite(s.blue)||!Finite(s.blackLevel))return false;
        if(i<c.count){if(connected&&((!c.simulation&&s.display>=Display.displays.Length)||GetWarp(i)==null||outputs[i].camera==null))return false;for(int j=0;j<i;j++)if(!c.simulation&&c.outputs[j].display==s.display)return false;}}
        return true;
    }
    public void Command(string json) {
        try {
            var j = JsonUtility.FromJson<Job>(json);
            if (j == null) return;
            id = j.id;
            error = "";
            if (!initialized) throw new Exception("Projection not initialized");
            if (j.action == "identify") {
                if (j.index >= 0 && j.index < config.count && materials[j.index] != null)
                    identifyUntil[j.index] = Time.unscaledTime + 3;
                return;
            }
            if (j.action != "config" || !Valid(j.config, true))
                throw new Exception("Invalid settings or unavailable display");
            // Persist successfully before applying the new outputs.
            Directory.CreateDirectory(Application.persistentDataPath);
            File.WriteAllText(SavePath, JsonUtility.ToJson(j.config, true));
            config = j.config;
            Apply();
            for (int i = config.count; i < MaxOutputs; i++)
                System.Threading.Volatile.Write(ref frames[i], null);
        } catch (Exception e) { error = e.Message; }
    }
    Vector4 Crop(int i){var s=config.outputs[i];if(config.mode=="mirror")return new Vector4(0,0,1,1);if(config.mode=="custom")return new Vector4(s.x,1-s.y-s.h,s.w,s.h);float overlap=config.count==1?0:config.overlap;float w=(1+overlap*(config.count-1))/config.count;return new Vector4(i*(w-overlap),0,w,1);}
    void Apply() {
        var usedDisplays = new bool[MaxOutputs];
        // Disable old standby cameras before assigning new physical destinations.
        for (int d = 0; d < MaxOutputs; d++)
            if (standbyCameras[d] != null) standbyCameras[d].enabled = false;

        for(int i=0;i<MaxOutputs;i++){
            var w=GetWarp(i);
            if(w==null||outputs[i].camera==null||materials[i]==null)continue;
            var cam=outputs[i].camera;
            var s=config.outputs[i];
            bool active=i<config.count&&(config.simulation||s.display<Display.displays.Length);
            cam.enabled=false;
            cam.targetTexture=null;
            w.GetComponent<MeshRenderer>().enabled=active;
            if(!active){
                identifyUntil[i]=0;
                continue;
            }
            // Restore the projection camera's original layer filter. Standby
            // cameras have their own empty mask, so they cannot render this mesh.
            cam.cullingMask=originalCullingMasks[i];
            if(config.simulation){
                if(previews[i]==null){previews[i]=new RenderTexture(640,360,24);previews[i].Create();}
                cam.targetTexture=previews[i];
            }
            else {
                if(s.display>0&&!Display.displays[s.display].active)Display.displays[s.display].Activate();
                cam.targetDisplay=s.display;
                managedDisplays[s.display]=true;
                usedDisplays[s.display]=true;
            }
            cam.enabled=true;
            cam.clearFlags=CameraClearFlags.SolidColor;
            cam.backgroundColor=Color.black;
            var m=materials[i];var crop=Crop(i);m.SetVector("_Crop",crop);m.SetFloat("_Brightness",Mathf.Clamp(s.brightness,0,2));m.SetFloat("_Gamma",Mathf.Clamp(s.gamma,.1f,4));m.SetFloat("_FlipX",s.flipX?1:0);m.SetFloat("_FlipY",s.flipY?1:0);m.SetFloat("_Blackout",s.blackout?1:0);m.SetFloat("_Test",s.test?1:0);float b=config.mode=="split"&&config.count>1?config.overlap/crop.z:0;
        bool manual=s.blendMode==1, off=s.blendMode==2;
        m.SetFloat("_Left",off?0:manual?Mathf.Clamp01(s.left):i>0?b:0);
        m.SetFloat("_Right",off?0:manual?Mathf.Clamp01(s.right):i<config.count-1?b:0);
        m.SetFloat("_Top",manual?Mathf.Clamp01(s.top):0);
        m.SetFloat("_Bottom",manual?Mathf.Clamp01(s.bottom):0);
        m.SetFloat("_BlendPower",Mathf.Clamp(s.blendPower,.1f,5));
        m.SetFloat("_BlendGamma",Mathf.Clamp(s.blendGamma,.1f,4));
        m.SetVector("_RGB",new Vector4(Mathf.Clamp(s.red,0,2),Mathf.Clamp(s.green,0,2),Mathf.Clamp(s.blue,0,2),0));
        m.SetFloat("_BlackLevel",Mathf.Clamp(s.blackLevel,0,.2f));m.SetFloat("_Id",i+1);
        }
        UpdateStandbyCameras(usedDisplays);
    }
    void LateUpdate(){if(!initialized)return;CapturePreviews();for(int i=0;i<MaxOutputs;i++){var w=GetWarp(i);if(w==null||outputs[i].camera==null||materials[i]==null)continue;var cam=outputs[i].camera;cam.orthographic=true;cam.orthographicSize=w.height*Mathf.Abs(w.transform.lossyScale.y)/2;cam.aspect=w.width*Mathf.Abs(w.transform.lossyScale.x)/(w.height*Mathf.Abs(w.transform.lossyScale.y));materials[i].SetFloat("_Identify",identifyUntil[i]>Time.unscaledTime?1:0);}}
    public string State(){var d=new ScreenInfo[Display.displays.Length];for(int i=0;i<d.Length;i++)d[i]=new ScreenInfo{index=i,width=Display.displays[i].systemWidth,height=Display.displays[i].systemHeight};int capacity=0;while(capacity<MaxOutputs && GetWarp(capacity)!=null && outputs[capacity].camera!=null)capacity++;return JsonUtility.ToJson(new Snapshot{capacity=capacity,config=config,displays=d,width=player!=null&&player.isPrepared?(int)player.width:sourceTexture!=null?sourceTexture.width:0,height=player!=null&&player.isPrepared?(int)player.height:sourceTexture!=null?sourceTexture.height:0,id=id,error=error,standbyDisplays=StandbyDisplays()});}
    void OnDestroy(){
        foreach(var cam in standbyCameras)if(cam!=null){cam.enabled=false;Destroy(cam.gameObject);}
        foreach(var o in outputs)if(o!=null&&o.camera!=null)o.camera.targetTexture=null;foreach(var r in previews)if(r!=null){r.Release();Destroy(r);}foreach(var m in materials)if(m!=null)Destroy(m);}
}
