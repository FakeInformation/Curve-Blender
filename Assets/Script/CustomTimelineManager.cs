using System;
using System.IO;
using UnityEngine;
using UnityEngine.Video;
using UnityEngine.Networking;

// Plain C# controller; instantiated by UnityHttpServer on the Unity main thread.
public class CustomTimelineManager
{
    [Serializable] public class Clip { public string type, name; public float duration = 10; public string aspect = "fit"; public bool mute; }
    [Serializable] public class Config { public bool enabled, autoPlay, loop; public Clip[] items = new Clip[0]; }
    [Serializable] class Snapshot { public Config config; public int index; public string status, error; public double time, duration; public bool seekable; }
    Config config = new Config();
    readonly string folder, path;
    readonly CoverImageManager cover;
    readonly VideoPlayer player;
    readonly Func<string,bool> validVideo;
    readonly Action<string,string> playVideo;
    readonly Action stop, standard;
    readonly string soundFolder;
    readonly AudioSource audio;
    UnityWebRequest loading;
    AudioClip soundClip;
    int index = -1;
    public static bool ValidTimelineSound(string name) {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 180 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains("/") || name.Contains("\\") || name.Contains(":")) return false;
        string ext = Path.GetExtension(name).ToLowerInvariant();
        return ext == ".mp3" || ext == ".wav" || ext == ".ogg";
    }
    private bool masterMute;
    public bool CurrentMuted => Active && Current.mute;
    public void SetAudio(float volume, bool mute) { masterMute = mute; audio.volume = volume; audio.mute = masterMute || CurrentMuted; }
    void ReleaseSound() {
        if (loading != null) { loading.Abort(); loading.Dispose(); loading = null; }
        audio.Stop(); audio.clip = null;
        if (soundClip != null) UnityEngine.Object.Destroy(soundClip);
        soundClip = null;
    }
    public void Dispose() { ReleaseSound(); }
    void LoadSound(string name) {
        string ext = Path.GetExtension(name).ToLowerInvariant();
        AudioType type = ext == ".wav" ? AudioType.WAV : ext == ".ogg" ? AudioType.OGGVORBIS : AudioType.MPEG;
        loading = UnityWebRequestMultimedia.GetAudioClip(new Uri(Path.Combine(soundFolder,name)).AbsoluteUri,type);
        loading.SendWebRequest();
    }
    bool paused;
    float remaining, deadline;
    public string Error = "";
    public bool Enabled => true;
    public bool Active => index >= 0;
    Clip Current => Active ? config.items[index] : null;
    public CustomTimelineManager(string folder, CoverImageManager cover, VideoPlayer player, Func<string,bool> validVideo, Action<string,string> playVideo, Action stop, Action standard, string soundFolder, AudioSource audio) {
        this.soundFolder=soundFolder; this.audio=audio;
        this.folder=folder; this.cover=cover; this.player=player; this.validVideo=validVideo; this.playVideo=playVideo; this.stop=stop; this.standard=standard;
        path=Path.Combine(Application.persistentDataPath,"custom-timeline.json");
    }
    void Validate(Config c, bool checkFiles) {
        if(c==null || c.items==null || c.items.Length>200) throw new IOException("Invalid timeline");
        foreach(var x in c.items) {
            if(x==null || (x.type!="image" && x.type!="video" && x.type!="sound")) throw new IOException("Invalid clip");
            bool image=x.type=="image";
            if(!(image?CoverImageManager.ValidName(x.name):x.type=="sound"?ValidTimelineSound(x.name):validVideo(x.name))) throw new IOException("Invalid filename");
            if(checkFiles && !File.Exists(Path.Combine(image?cover.Folder:x.type=="sound"?soundFolder:folder,x.name))) throw new IOException("Missing file: "+x.name);
            if(float.IsNaN(x.duration)||float.IsInfinity(x.duration)) throw new IOException("Invalid duration");
            x.duration=Mathf.Clamp(x.duration,1,86400); x.aspect=x.aspect=="fill"||x.aspect=="stretch"?x.aspect:"fit";
        }
    }
    public void Load(){try{if(File.Exists(path)){var c=JsonUtility.FromJson<Config>(File.ReadAllText(path));Validate(c,false);config=c;PruneMissing();}}catch(Exception e){Error=e.Message;}}
    float nextFileCheck;
    bool Exists(Clip x) => File.Exists(Path.Combine(x.type == "image" ? cover.Folder : x.type == "sound" ? soundFolder : folder, x.name));
    public bool IsCurrent(string type, string name) => Active && Current.type == type && string.Equals(Current.name, name, StringComparison.OrdinalIgnoreCase);
    public void StopIfCurrent(string type, string name) { if (IsCurrent(type, name)) Stop(); }
    public void PruneMissing() {
        var old = config.items;
        var kept = Array.FindAll(old, Exists);
        if (kept.Length == old.Length) return;
        int newIndex = -1;
        if (Active) {
            newIndex = Array.IndexOf(kept, Current);
            if (newIndex < 0) Stop();
        }
        config.items = kept;
        index = newIndex;
        File.WriteAllText(path, JsonUtility.ToJson(config, true));
    }
    public bool Contains(string type,string name)=>Array.Exists(config.items,x=>x.type==type&&x.name==name);
    public void EnterMode(){config.enabled=true;Stop();if(config.autoPlay&&config.items.Length>0) Start(0);}
    void Stop(){ReleaseSound();index=-1;paused=false;audio.mute=masterMute;stop();}
    void Start(int i){
        if(!Enabled) throw new IOException("Enable Custom mode first");
        Stop(); if(i<0||i>=config.items.Length)return;
        index=i; var x=Current; audio.mute = masterMute || x.mute;
        try {
            if(x.type=="image") { if(!cover.ShowCustom(x.name,x.aspect))throw new IOException("Cannot load "+x.name); remaining=x.duration;deadline=Time.unscaledTime+remaining; }
            else if(x.type=="sound") LoadSound(x.name);
            else {player.isLooping=false;playVideo(x.name,x.aspect);}
        }catch(Exception e){Fail(e.Message);}
    }
    public void Fail(string error){Stop();Error=error;}
    void Next(){int i=index+1;if(i>=config.items.Length)i=config.loop?0:-1;Start(i);}
    public void VideoEnded(){if(Active&&Current.type=="video")Next();}
    public void Tick(){
        if (Time.unscaledTime >= nextFileCheck) {
            nextFileCheck = Time.unscaledTime + 1f;
            try { PruneMissing(); } catch (Exception e) { Error = e.Message; }
        }
        if(!Active) return;
        if(Current.type=="sound") {
            if(loading!=null && loading.isDone) {
                try { if(loading.result!=UnityWebRequest.Result.Success) throw new IOException(loading.error); soundClip=DownloadHandlerAudioClip.GetContent(loading); if(soundClip==null) throw new IOException("Cannot decode sound"); audio.clip=soundClip; loading.Dispose(); loading=null; if(!paused) audio.Play(); }
                catch(Exception e){Fail(e.Message);return;}
            } else if(loading==null && soundClip!=null && !paused && !audio.isPlaying) Next();
        } else if(!paused&&Current.type=="image"&&Time.unscaledTime>=deadline) Next();
    }
    public void Command(string action,Config c,int i,float value=0){
        Error="";
        if(action=="custom-save"){
            Validate(c,true);c.enabled=true;if(Active && c.enabled)throw new IOException("Stop timeline before editing");
            bool was=Enabled;File.WriteAllText(path,JsonUtility.ToJson(c,true));if(was&&!c.enabled){Stop();config=c;standard();}else{config=c;if(!was&&Enabled)EnterMode();}return;
        }
        if(!Enabled)throw new IOException("Enable Custom mode first");
        switch(action){
            case "custom-play": if(paused&&Active&&i==index){paused=false;if(Current.type=="image")deadline=Time.unscaledTime+remaining;else if(Current.type=="sound"){if(soundClip!=null){if(audio.timeSamples==0)audio.Play();else audio.UnPause();}}else player.Play();}else Start(i);break;
            case "custom-pause": if(Active&&!paused){paused=true;if(Current.type=="image")remaining=Mathf.Max(0,deadline-Time.unscaledTime);else if(Current.type=="sound")audio.Pause();else if(player.isPrepared)player.Pause();else {Stop();}}break;
            case "custom-seek":
                if(!Active || i!=index || float.IsNaN(value) || float.IsInfinity(value)) throw new IOException("Seek rejected: clip changed or invalid position");
                if(Current.type=="image") { remaining=Mathf.Max(0,Current.duration-Mathf.Clamp(value,0,Current.duration)); deadline=Time.unscaledTime+remaining; }
                else if(Current.type=="sound") { if(soundClip==null)throw new IOException("Sound is preparing"); audio.time=Mathf.Clamp(value,0,Mathf.Max(0,soundClip.length-0.05f)); }
                else {
                    if(!player.isPrepared) throw new IOException("Video is still preparing");
                    if(!player.canSetTime) throw new IOException("VideoPlayer cannot seek this source");
                    double target = Math.Max(0, Math.Min(Math.Max(0, player.length - 0.05), value));
                    player.time = target;
                }
                break;
            case "custom-stop": Stop();break;
            case "custom-next": if(Active)Next();else Start(0);break;
            case "custom-prev": Start(Math.Max(0,index-1));break;
            default:throw new IOException("Unknown custom command");
        }
    }
    public string State(){double t=0,d=0;if(Active){if(Current.type=="image"){d=Current.duration;t=Math.Max(0,d-(paused?remaining:Math.Max(0,deadline-Time.unscaledTime)));}else if(Current.type=="sound"){if(soundClip!=null){t=audio.time;d=soundClip.length;}}else if(player.isPrepared){t=player.time;d=player.length;}}return JsonUtility.ToJson(new Snapshot{config=config,index=index,status=!Active?"Stopped":paused?"Paused":(Current.type=="video"&&!player.isPrepared||Current.type=="sound"&&loading!=null)?"Preparing":"Playing",error=Error,time=t,duration=d,seekable=Active&&(Current.type=="image"||(Current.type=="sound"?soundClip!=null:player.isPrepared&&player.canSetTime))});}
}
