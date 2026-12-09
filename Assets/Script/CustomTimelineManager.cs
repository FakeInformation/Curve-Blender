using System;
using System.IO;
using UnityEngine;
using UnityEngine.Video;

// Plain C# controller; instantiated by UnityHttpServer on the Unity main thread.
public class CustomTimelineManager
{
    [Serializable] public class Clip { public string type, name; public float duration = 10; public string aspect = "fit"; }
    [Serializable] public class Config { public bool enabled, autoPlay, loop; public Clip[] items = new Clip[0]; }
    [Serializable] class Snapshot { public Config config; public int index; public string status, error; public double time, duration; public bool seekable; }
    Config config = new Config();
    readonly string folder, path;
    readonly CoverImageManager cover;
    readonly VideoPlayer player;
    readonly Func<string,bool> validVideo;
    readonly Action<string,string> playVideo;
    readonly Action stop, standard;
    int index = -1;
    bool paused;
    float remaining, deadline;
    public string Error = "";
    public bool Enabled => true;
    public bool Active => index >= 0;
    Clip Current => Active ? config.items[index] : null;
    public CustomTimelineManager(string folder, CoverImageManager cover, VideoPlayer player, Func<string,bool> validVideo, Action<string,string> playVideo, Action stop, Action standard) {
        this.folder=folder; this.cover=cover; this.player=player; this.validVideo=validVideo; this.playVideo=playVideo; this.stop=stop; this.standard=standard;
        path=Path.Combine(Application.persistentDataPath,"custom-timeline.json");
    }
    void Validate(Config c, bool checkFiles) {
        if(c==null || c.items==null || c.items.Length>200) throw new IOException("Invalid timeline");
        foreach(var x in c.items) {
            if(x==null || (x.type!="image" && x.type!="video")) throw new IOException("Invalid clip");
            bool image=x.type=="image";
            if(!(image?CoverImageManager.ValidName(x.name):validVideo(x.name))) throw new IOException("Invalid filename");
            if(checkFiles && !File.Exists(Path.Combine(image?cover.Folder:folder,x.name))) throw new IOException("Missing file: "+x.name);
            if(float.IsNaN(x.duration)||float.IsInfinity(x.duration)) throw new IOException("Invalid duration");
            x.duration=Mathf.Clamp(x.duration,1,86400); x.aspect=x.aspect=="fill"||x.aspect=="stretch"?x.aspect:"fit";
        }
    }
    public void Load(){try{if(File.Exists(path)){var c=JsonUtility.FromJson<Config>(File.ReadAllText(path));Validate(c,false);config=c;}}catch(Exception e){Error=e.Message;}}
    public bool Contains(string type,string name)=>Array.Exists(config.items,x=>x.type==type&&x.name==name);
    public void EnterMode(){config.enabled=true;Stop();if(config.autoPlay&&config.items.Length>0) Start(0);}
    void Stop(){index=-1;paused=false;stop();}
    void Start(int i){
        if(!Enabled) throw new IOException("Enable Custom mode first");
        Stop(); if(i<0||i>=config.items.Length)return;
        index=i; var x=Current;
        try {
            if(x.type=="image") { if(!cover.ShowCustom(x.name,x.aspect))throw new IOException("Cannot load "+x.name); remaining=x.duration;deadline=Time.unscaledTime+remaining; }
            else {player.isLooping=false;playVideo(x.name,x.aspect);}
        }catch(Exception e){Fail(e.Message);}
    }
    public void Fail(string error){Stop();Error=error;}
    void Next(){int i=index+1;if(i>=config.items.Length)i=config.loop?0:-1;Start(i);}
    public void VideoEnded(){if(Active&&Current.type=="video")Next();}
    public void Tick(){if(Active&&!paused&&Current.type=="image"&&Time.unscaledTime>=deadline)Next();}
    public void Command(string action,Config c,int i,float value=0){
        Error="";
        if(action=="custom-save"){
            Validate(c,true);c.enabled=true;if(Active && c.enabled)throw new IOException("Stop timeline before editing");
            bool was=Enabled;File.WriteAllText(path,JsonUtility.ToJson(c,true));if(was&&!c.enabled){Stop();config=c;standard();}else{config=c;if(!was&&Enabled)EnterMode();}return;
        }
        if(!Enabled)throw new IOException("Enable Custom mode first");
        switch(action){
            case "custom-play": if(paused&&Active&&i==index){paused=false;if(Current.type=="image")deadline=Time.unscaledTime+remaining;else player.Play();}else Start(i);break;
            case "custom-pause": if(Active&&!paused){paused=true;if(Current.type=="image")remaining=Mathf.Max(0,deadline-Time.unscaledTime);else if(player.isPrepared)player.Pause();else {Stop();}}break;
            case "custom-seek":
                if(!Active || i!=index || float.IsNaN(value) || float.IsInfinity(value)) throw new IOException("Seek rejected: clip changed or invalid position");
                if(Current.type=="image") { remaining=Mathf.Max(0,Current.duration-Mathf.Clamp(value,0,Current.duration)); deadline=Time.unscaledTime+remaining; }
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
    public string State(){double t=0,d=0;if(Active){if(Current.type=="image"){d=Current.duration;t=Math.Max(0,d-(paused?remaining:Math.Max(0,deadline-Time.unscaledTime)));}else if(player.isPrepared){t=player.time;d=player.length;}}return JsonUtility.ToJson(new Snapshot{config=config,index=index,status=!Active?"Stopped":paused?"Paused":Current.type=="video"&&!player.isPrepared?"Preparing":"Playing",error=Error,time=t,duration=d,seekable=Active&&(Current.type=="image"||(player.isPrepared&&player.canSetTime))});}
}
