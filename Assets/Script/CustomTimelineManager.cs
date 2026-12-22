using System;
using System.IO;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Video;
using UnityEngine.Networking;

// One visual output (highest active V layer wins) + independent mixed A layers.
// All media are positioned against one unscaled timeline clock.
public class CustomTimelineManager
{
    [Serializable] public class Clip {
        public string type, name;
        public float duration = 10, start;
        public int layer;
        public string aspect = "fit";
        public bool mute;
    }
    [Serializable] public class Config {
        public bool enabled = true, autoPlay, loop;
        public int version, visualLayers = 2, audioLayers = 2;
        public Clip[] items = new Clip[0];
    }
    [Serializable] class Snapshot {
        public Config config;
        public int index, visualIndex;
        public int[] activeIndices;
        public string status, error;
        public double time, duration, visualTime;
        public bool seekable, running;
    }
    class Voice {
        public int index;
        public AudioSource source;
        public UnityWebRequest loading;
        public AudioClip clip;
    }
    Config config = new Config { version = 2 };
    readonly string folder, path, soundFolder;
    readonly CoverImageManager cover;
    readonly VideoPlayer player;
    readonly Func<string,bool> validVideo;
    readonly Action<string,string> playVideo;
    readonly Action stop, standard;
    readonly AudioSource audio;
    readonly Dictionary<int,Voice> voices = new Dictionary<int,Voice>();
    bool running, paused, masterMute, videoEnded;
    int visualIndex = -1;
    double position, lastTick;
    float volume = 1, nextFileCheck;
    public string Error = "";
    public bool Enabled => true;
    public bool Active => running;
    public bool CurrentMuted => visualIndex >= 0 && config.items[visualIndex].mute;
    double Duration {
        get { double d = 0; foreach (var x in config.items) d = Math.Max(d, x.start + x.duration); return d; }
    }
    double Now => Time.realtimeSinceStartupAsDouble;
    bool At(Clip x) => position >= x.start && position < x.start + x.duration;
    public CustomTimelineManager(string folder, CoverImageManager cover, VideoPlayer player, Func<string,bool> validVideo, Action<string,string> playVideo, Action stop, Action standard, string soundFolder, AudioSource audio) {
        this.folder=folder; this.cover=cover; this.player=player; this.validVideo=validVideo;
        this.playVideo=playVideo; this.stop=stop; this.standard=standard; this.soundFolder=soundFolder; this.audio=audio;
        path=Path.Combine(Application.persistentDataPath,"custom-timeline.json");
    }
    public static bool ValidTimelineSound(string name) {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 180 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains("/") || name.Contains("\\") || name.Contains(":")) return false;
        string ext=Path.GetExtension(name).ToLowerInvariant();
        return ext==".mp3" || ext==".wav" || ext==".ogg";
    }
    bool Exists(Clip x) => File.Exists(Path.Combine(x.type=="image"?cover.Folder:x.type=="sound"?soundFolder:folder,x.name));
    static bool Finite(float x) => !float.IsNaN(x) && !float.IsInfinity(x);
    void Validate(Config c, bool checkFiles) {
        if(c==null || c.items==null || c.items.Length>200) throw new IOException("Invalid timeline");
        bool legacy=c.version<2;
        if(legacy) { c.visualLayers=2; c.audioLayers=2; }
        if(c.visualLayers<1||c.visualLayers>8||c.audioLayers<1||c.audioLayers>8) throw new IOException("Layer count must be 1–8");
        float cursor=0;
        foreach(var x in c.items) {
            if(x==null || (x.type!="image"&&x.type!="video"&&x.type!="sound")) throw new IOException("Invalid clip");
            if(!(x.type=="image"?CoverImageManager.ValidName(x.name):x.type=="sound"?ValidTimelineSound(x.name):validVideo(x.name))) throw new IOException("Invalid filename");
            if(checkFiles&&!Exists(x)) throw new IOException("Missing file: "+x.name);
            if(!Finite(x.duration)||x.duration<0.05f||x.duration>86400) throw new IOException("Invalid duration");
            if(legacy) { x.start=cursor; x.layer=0; cursor+=x.duration; }
            if(!Finite(x.start)||x.start<0||x.start+x.duration>604800) throw new IOException("Invalid start time");
            if(x.layer<0||x.layer>=(x.type=="sound"?c.audioLayers:c.visualLayers)) throw new IOException("Invalid layer");
            x.aspect=x.aspect=="fill"||x.aspect=="stretch"?x.aspect:"fit";
        }
        for(int i=0;i<c.items.Length;i++) for(int j=i+1;j<c.items.Length;j++) {
            var a=c.items[i]; var b=c.items[j];
            if((a.type=="sound")== (b.type=="sound") && a.layer==b.layer &&
                a.start < b.start+b.duration-0.0001f && b.start<a.start+a.duration-0.0001f)
                throw new IOException("Clips overlap on the same layer");
        }
        c.version=2; c.enabled=true;
    }
    public void Load() {
        try { if(File.Exists(path)) {
            var c=JsonUtility.FromJson<Config>(File.ReadAllText(path));
            bool migrate=c.version<2;
            Validate(c,false);
            if(migrate) {
                string backup=path+".legacy.bak";
                if(!File.Exists(backup)) File.Copy(path,backup);
                File.WriteAllText(path,JsonUtility.ToJson(c,true));
            }
            config=c; PruneMissing();
        }} catch(Exception e) { Error=e.Message; }
    }
    public void SetAudio(float v,bool mute) {
        volume=v; masterMute=mute;
        foreach(var voice in voices.Values) {
            voice.source.volume=volume;
            voice.source.mute=masterMute||config.items[voice.index].mute;
        }
    }
    void ReleaseVoice(Voice v) {
        if(v.loading!=null) { v.loading.Abort(); v.loading.Dispose(); v.loading=null; }
        v.source.Stop(); v.source.clip=null;
        if(v.clip!=null) UnityEngine.Object.Destroy(v.clip);
        UnityEngine.Object.Destroy(v.source);
    }
    void ReleaseSounds() { foreach(var v in voices.Values) ReleaseVoice(v); voices.Clear(); }
    void ClearMedia() {
        ReleaseSounds(); visualIndex=-1; videoEnded=false; stop();
    }
    void Stop() { running=false; paused=false; position=0; ClearMedia(); }
    public void Dispose() { ReleaseSounds(); }
    public bool Contains(string type,string name) => Array.Exists(config.items,x=>x.type==type&&x.name==name);
    public bool IsCurrent(string type,string name) => running && Array.Exists(config.items,x=>At(x)&&x.type==type&&string.Equals(x.name,name,StringComparison.OrdinalIgnoreCase));
    public void StopIfCurrent(string type,string name) { if(IsCurrent(type,name)) Stop(); }
    public void PruneMissing() {
        var kept=Array.FindAll(config.items,Exists);
        if(kept.Length==config.items.Length) return;
        if(running) Stop();
        config.items=kept;
        File.WriteAllText(path,JsonUtility.ToJson(config,true));
    }
    public void EnterMode() { Stop(); if(config.autoPlay&&Duration>0) Start(0); }
    void Start(double at) {
        Stop(); if(Duration<=0) return;
        running=true; position=Math.Max(0,Math.Min(at,Math.Max(0,Duration-0.001)));
        lastTick=Now; SyncMedia();
    }
    public void Fail(string error) { Stop(); Error=error; }
    int VisualAt() {
        int best=-1;
        for(int i=0;i<config.items.Length;i++) {
            var x=config.items[i];
            if(x.type!="sound"&&At(x)&&(best<0||x.layer>config.items[best].layer)) best=i;
        }
        return best;
    }
    void StartVoice(int i) {
        var x=config.items[i];
        var source=audio.gameObject.AddComponent<AudioSource>();
        source.playOnAwake=false; source.spatialBlend=0; source.volume=volume;
        source.mute=masterMute||x.mute;
        var v=new Voice { index=i, source=source };
        voices.Add(i,v);
        var ext=Path.GetExtension(x.name).ToLowerInvariant();
        var type=ext==".wav"?AudioType.WAV:ext==".ogg"?AudioType.OGGVORBIS:AudioType.MPEG;
        v.loading=UnityWebRequestMultimedia.GetAudioClip(new Uri(Path.Combine(soundFolder,x.name)).AbsoluteUri,type);
        v.loading.SendWebRequest();
    }
    void SyncMedia() {
        if(!running) return;
        int target=VisualAt();
        if(target!=visualIndex) {
            stop(); visualIndex=target; videoEnded=false;
            if(target>=0) {
                var x=config.items[target];
                if(x.type=="image") { if(!cover.ShowCustom(x.name,x.aspect)) throw new IOException("Cannot load "+x.name); }
                else { player.isLooping=false; playVideo(x.name,x.aspect); }
            }
        }
        var expired=new List<int>();
        foreach(var pair in voices) if(!At(config.items[pair.Key])) expired.Add(pair.Key);
        foreach(int i in expired) { ReleaseVoice(voices[i]); voices.Remove(i); }
        for(int i=0;i<config.items.Length;i++) {
            var x=config.items[i];
            if(x.type=="sound"&&At(x)&&!voices.ContainsKey(i)) StartVoice(i);
        }
        foreach(var v in voices.Values) {
            if(v.loading==null||!v.loading.isDone) continue;
            if(v.loading.result!=UnityWebRequest.Result.Success) throw new IOException(v.loading.error);
            v.clip=DownloadHandlerAudioClip.GetContent(v.loading);
            if(v.clip==null) throw new IOException("Cannot decode sound");
            v.loading.Dispose(); v.loading=null;
            v.source.clip=v.clip;
            double offset=position-config.items[v.index].start;
            if(!paused&&offset<v.clip.length) { v.source.time=(float)Math.Max(0,offset); v.source.Play(); }
        }
    }
    // Called by UnityHttpServer instead of its normal single-video autoplay callback.
    public void VideoPrepared() {
        if(!running||visualIndex<0||config.items[visualIndex].type!="video") return;
        double offset=Math.Max(0,position-config.items[visualIndex].start);
        if(player.length>0&&offset>=player.length) { videoEnded=true; return; }
        if(player.canSetTime) player.time=offset;
        else if(offset>0.5) Error="Video source does not support accurate seeking";
        if(!paused) player.Play();
    }
    public void VideoEnded() { videoEnded=true; }
    void Advance() {
        double now=Now;
        if(!paused) position+=Math.Max(0,now-lastTick);
        lastTick=now;
    }
    public void Tick() {
        try {
            if(Time.unscaledTime>=nextFileCheck) { nextFileCheck=Time.unscaledTime+1; PruneMissing(); }
            if(!running) return;
            Advance();
            if(position>=Duration) {
                if(config.loop&&Duration>0) { Start(position%Duration); } else { Stop(); }
                return;
            }
            SyncMedia();
        } catch(Exception e) { Fail(e.Message); }
    }
    void Resume() {
        paused=false; lastTick=Now;
        if(visualIndex>=0&&config.items[visualIndex].type=="video"&&player.isPrepared&&!videoEnded) player.Play();
        foreach(var v in voices.Values) if(v.clip!=null) {
            double t=position-config.items[v.index].start;
            if(t<v.clip.length) { v.source.time=(float)Math.Max(0,t); v.source.Play(); }
        }
    }
    public void Command(string action,Config c,int i,float value=0) {
        Error="";
        if(action=="custom-save") {
            if(running) throw new IOException("Stop timeline before editing");
            Validate(c,true); File.WriteAllText(path,JsonUtility.ToJson(c,true)); config=c; return;
        }
        switch(action) {
            case "custom-play":
                if(paused&&running) Resume();
                else if(!running) Start(i>=0&&i<config.items.Length?config.items[i].start:0);
                break;
            case "custom-pause":
                if(running&&!paused) { Advance(); paused=true; if(visualIndex>=0&&config.items[visualIndex].type=="video"&&player.isPrepared) player.Pause(); foreach(var v in voices.Values) v.source.Pause(); }
                break;
            case "custom-seek":
                if(!running||!Finite(value)||value<0||value>Duration) throw new IOException("Invalid seek position");
                ClearMedia(); position=Math.Min(value,Math.Max(0,Duration-0.001)); lastTick=Now; SyncMedia(); break;
            case "custom-stop": Stop(); break;
            case "custom-next":
                double next=double.PositiveInfinity;
                foreach(var x in config.items) if(x.start>position+0.01) next=Math.Min(next,x.start);
                if(double.IsInfinity(next)) { if(config.loop) Start(0); else Stop(); } else Start(next);
                break;
            case "custom-prev":
                double prev=0;
                foreach(var x in config.items) if(x.start<position-0.1) prev=Math.Max(prev,x.start);
                Start(prev); break;
            default: throw new IOException("Unknown custom command");
        }
    }
    public string State() {
        var active=new List<int>();
        bool preparing=false;
        if(running) {
            for(int i=0;i<config.items.Length;i++) if(At(config.items[i])) active.Add(i);
            preparing=visualIndex>=0&&config.items[visualIndex].type=="video"&&!player.isPrepared&&!videoEnded;
            foreach(var v in voices.Values) if(v.loading!=null) preparing=true;
        }
        return JsonUtility.ToJson(new Snapshot {
            config=config,index=running?(visualIndex>=0?visualIndex:active.Count>0?active[0]:0):-1,
            visualIndex=visualIndex,activeIndices=active.ToArray(),running=running,
            status=!running?"Stopped":paused?"Paused":preparing?"Preparing":"Playing",error=Error,
            time=position,duration=Duration,visualTime=visualIndex>=0?Math.Max(0,position-config.items[visualIndex].start):0,seekable=running&&Duration>0
        });
    }
}
