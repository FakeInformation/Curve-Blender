namespace LidarA1
{
    using System;
    using System.Collections.Generic;
    using UnityEngine;

    [Serializable] public class Settings
    {
        public string port="COM3";
        public float minX=-1000,maxX=1000,minY=150,maxY=1800;
        public float viewRange=2500, minDistance=150,maxDistance=6000;
        public int minQuality=10,minPoints=2;
        public bool objectSizeFilter=false;
        public float minObjectSize=8,maxObjectSize=40;
        public int maxObjectPoints=0; // zero means unlimited
        public float clusterRadius=45,maxClusterSize=180,backgroundDelta=60,matchPixels=180,smoothing=.65f;
        public int captureFrames=20, missedFrames=2,maxTouches=10;
        public bool backgroundEnabled=false;
        public bool mirrorPlotX=true, flipOutputX=false;
        public float roiRotation=0, plotRotation=0;
        public int outputWidth=1920, outputHeight=1080;
        public bool flipOutputY=false,useHomography=false;
        public Vector2 Center => new Vector2((minX+maxX)/2,(minY+maxY)/2);
        public static Vector2 Rotate(Vector2 p,float degrees){float a=degrees*Mathf.Deg2Rad;return new Vector2(p.x*Mathf.Cos(a)-p.y*Mathf.Sin(a),p.x*Mathf.Sin(a)+p.y*Mathf.Cos(a));}
        public Vector2 ToLocal(Vector2 p)=>Center+Rotate(p-Center,-roiRotation);
        public Vector2 ToWorld(Vector2 p)=>Center+Rotate(p-Center,roiRotation);
        public bool Contains(Vector2 p){p=ToLocal(p);return p.x>=minX&&p.x<=maxX&&p.y>=minY&&p.y<=maxY;}
        public Vector2 AutoMap(Vector2 p){p=ToLocal(p);float u=Mathf.InverseLerp(minX,maxX,p.x);return new Vector2((mirrorPlotX?1-u:u)*1920,(1-Mathf.InverseLerp(minY,maxY,p.y))*1080);}
        public Vector2[] corners=new Vector2[0];
        public float[] background=new float[0];

        public bool Validate()
        {
            bool F(float n)=>!float.IsNaN(n)&&!float.IsInfinity(n);
            if(outputWidth<1||outputHeight<1||!F(plotRotation)||!F(roiRotation)||!F(minX)||!F(maxX)||!F(minY)||!F(maxY)||minX>=maxX||minY>=maxY||
               !F(viewRange)||viewRange<100||viewRange>20000||!F(minDistance)||!F(maxDistance)||minDistance<0||maxDistance<=minDistance||
               !F(clusterRadius)||clusterRadius<=0||!F(maxClusterSize)||maxClusterSize<clusterRadius||
               !F(backgroundDelta)||backgroundDelta<0||!F(matchPixels)||matchPixels<=0||!F(smoothing)||smoothing<0||smoothing>1||
               !F(minObjectSize)||!F(maxObjectSize)||minObjectSize<0||maxObjectSize<minObjectSize||maxObjectPoints<0||(maxObjectPoints!=0&&maxObjectPoints<minPoints)||
               minQuality<0||minQuality>63||minPoints<1||captureFrames<1||captureFrames>200||missedFrames<0||missedFrames>10||maxTouches<1||maxTouches>32)return false;
            if(corners==null||background==null||(corners.Length!=0&&corners.Length!=4)||(background.Length!=0&&background.Length!=360)) return false;
            foreach(float n in background)if(!F(n)||n<0)return false;
            return true;
        }
    }

    // Maps ordered TL, TR, BR, BL sensor points in millimetres to 1920 x 1080.
    public sealed class Homography
    {
        readonly double[] h;
        Homography(double[] coefficients){h=coefficients;}
        public static bool TryCreate(Vector2[] src,out Homography result)
        {
            result=null;
            if(src==null||src.Length!=4)return false;
            // Reject self-intersecting, concave and nearly collinear quadrilaterals.
            float sign=0;
            for(int i=0;i<4;i++)
            {
                Vector2 p=src[i],a=src[(i+1)%4]-p,b=src[(i+2)%4]-src[(i+1)%4];
                if(float.IsNaN(p.x)||float.IsInfinity(p.x)||float.IsNaN(p.y)||float.IsInfinity(p.y))return false;
                float c=a.x*b.y-a.y*b.x;
                if(Mathf.Abs(c)<1)return false;
                if(i==0)sign=Mathf.Sign(c);else if(Mathf.Sign(c)!=sign)return false;
            }
            // Translate the input origin to its centroid to avoid singular h33 at sensor origin.
            Vector2 center=(src[0]+src[1]+src[2]+src[3])/4;
            double[,] a8=new double[8,9];
            Vector2[] dst={new Vector2(0,0),new Vector2(1,0),new Vector2(1,1),new Vector2(0,1)};
            for(int i=0;i<4;i++)
            {
                double x=(src[i].x-center.x)/1000d,y=(src[i].y-center.y)/1000d,u=dst[i].x,v=dst[i].y;int r=i*2;
                a8[r,0]=x;a8[r,1]=y;a8[r,2]=1;a8[r,6]=-u*x;a8[r,7]=-u*y;a8[r,8]=u;
                a8[r+1,3]=x;a8[r+1,4]=y;a8[r+1,5]=1;a8[r+1,6]=-v*x;a8[r+1,7]=-v*y;a8[r+1,8]=v;
            }
            for(int c=0;c<8;c++)
            {
                int pivot=c;
                for(int r=c+1;r<8;r++)if(Math.Abs(a8[r,c])>Math.Abs(a8[pivot,c]))pivot=r;
                if(Math.Abs(a8[pivot,c])<1e-10)return false;
                for(int j=c;j<=8;j++){double t=a8[c,j];a8[c,j]=a8[pivot,j];a8[pivot,j]=t;}
                double div=a8[c,c];for(int j=c;j<=8;j++)a8[c,j]/=div;
                for(int r=0;r<8;r++)if(r!=c){double k=a8[r,c];for(int j=c;j<=8;j++)a8[r,j]-=k*a8[c,j];}
            }
            double[] coeff=new double[10];
            for(int i=0;i<8;i++)coeff[i]=a8[i,8];coeff[8]=center.x;coeff[9]=center.y;
            result=new Homography(coeff);
            for(int i=0;i<4;i++)if(!result.Map(src[i],out Vector2 p)||Vector2.Distance(p,new Vector2(dst[i].x*1920,dst[i].y*1080))>.1f){result=null;return false;}
            return true;
        }

        public bool Map(Vector2 mm,out Vector2 pixel)
        {
            double x=(mm.x-h[8])/1000,y=(mm.y-h[9])/1000,z=h[6]*x+h[7]*y+1;
            pixel=default;if(Math.Abs(z)<1e-10)return false;
            double u=(h[0]*x+h[1]*y+h[2])/z,v=(h[3]*x+h[4]*y+h[5])/z;
            if(double.IsNaN(u)||double.IsNaN(v)||double.IsInfinity(u)||double.IsInfinity(v))return false;
            pixel=new Vector2((float)(u*1920),(float)(v*1080));return true;
        }
    }

    [Serializable] public struct ClusterInfo
    {
        public Vector2 center; public float size; public int count; public bool accepted;
    }
    public sealed class Detector
    {
        public readonly List<Vector2> raw=new List<Vector2>(), foreground=new List<Vector2>(), clusters=new List<Vector2>();
        public readonly List<ClusterInfo> clusterInfo=new List<ClusterInfo>();
        public int Remaining {get;private set;}
        float[] capture;
        public static Vector2 Cartesian(Sample p)
        {
            float a=p.angle*Mathf.Deg2Rad;
            return new Vector2(Mathf.Cos(a)*p.mm,Mathf.Sin(a)*p.mm);
        }
        static int Bin(float angle)=>Mathf.RoundToInt(angle)%360;
        public void StartCapture(Settings s){capture=new float[360];Remaining=s.captureFrames;}
        public void CancelCapture(){Remaining=0;capture=null;}
        public void Process(Sample[] scan,Settings s,Func<Vector2,bool> regionFilter=null)
        {
            raw.Clear();foreground.Clear();clusters.Clear();clusterInfo.Clear();
            bool recording=Remaining>0;
            foreach(Sample p in scan)
            {
                if(p.mm<s.minDistance||p.mm>s.maxDistance||p.quality<s.minQuality)continue;
                Vector2 mm=Cartesian(p);raw.Add(mm);int bin=Bin(p.angle);
                if(recording)
                {
                    if(capture[bin]==0||p.mm<capture[bin])capture[bin]=p.mm;
                    continue;
                }
                if(regionFilter!=null ? !regionFilter(mm) : !s.Contains(mm))continue;
                if(s.backgroundEnabled&&s.background.Length==360)
                {
                    float bg=0;
                    for(int d=-1;d<=1;d++){float n=s.background[(bin+d+360)%360];if(n>0&&(bg==0||n<bg))bg=n;}
                    if(bg>0&&p.mm>=bg-s.backgroundDelta)continue;
                }
                foreground.Add(mm);
            }
            if(recording){if(--Remaining==0){s.background=capture;s.backgroundEnabled=true;capture=null;}return;}
            // Single-link spatial clustering. Limit input to protect frame time.
            int nPoints=Mathf.Min(foreground.Count,4000);
            bool[] used=new bool[nPoints];var queue=new List<int>(128);
            float radius2=s.clusterRadius*s.clusterRadius;
            for(int i=0;i<nPoints;i++)
            {
                if(used[i])continue;
                queue.Clear();queue.Add(i);used[i]=true;
                Vector2 sum=Vector2.zero,min=foreground[i],max=min;
                for(int q=0;q<queue.Count;q++)
                {
                    Vector2 p=foreground[queue[q]];sum+=p;min=Vector2.Min(min,p);max=Vector2.Max(max,p);
                    for(int j=0;j<nPoints;j++)if(!used[j]&&(foreground[j]-p).sqrMagnitude<=radius2){used[j]=true;queue.Add(j);}
                }
                float diameter2=0;
                for(int a=0;a<queue.Count;a++)for(int b=a+1;b<queue.Count;b++)
                    diameter2=Mathf.Max(diameter2,(foreground[queue[a]]-foreground[queue[b]]).sqrMagnitude);
                float diameter=Mathf.Sqrt(diameter2);
                bool accepted=queue.Count>=s.minPoints && (s.objectSizeFilter
                    ? diameter>=s.minObjectSize && diameter<=s.maxObjectSize && (s.maxObjectPoints==0||queue.Count<=s.maxObjectPoints)
                    : (max-min).magnitude<=s.maxClusterSize);
                Vector2 center=sum/queue.Count;
                clusterInfo.Add(new ClusterInfo{center=center,size=diameter,count=queue.Count,accepted=accepted});
                if(accepted)clusters.Add(center);
            }
        }
    }

    [Serializable] public struct Contact
    {
        public int id;
        public Vector2 pixel;
        public Contact(int id,Vector2 pixel){this.id=id;this.pixel=pixel;}
    }
    public sealed class Tracker
    {
        sealed class Track {public Contact contact;public int missed;}
        readonly List<Track> tracks=new List<Track>();
        int nextId=1;
        public event Action<Contact> Down,Move,Up;
        public readonly List<Contact> Active=new List<Contact>();
        public void Clear()
        {
            foreach(var t in tracks)Up?.Invoke(t.contact);
            tracks.Clear();Active.Clear();
        }
        public void Step(List<Vector2> points, Settings s)
        {
            bool[] matched=new bool[tracks.Count], consumed=new bool[points.Count];
            // Greedy globally closest matching; retains IDs during short missed scans.
            for(;;)
            {
                int ti=-1,pi=-1;float best=s.matchPixels*s.matchPixels;
                for(int t=0;t<tracks.Count;t++)if(!matched[t])
                    for(int p=0;p<points.Count;p++)if(!consumed[p])
                    {float d=(tracks[t].contact.pixel-points[p]).sqrMagnitude;if(d<=best){best=d;ti=t;pi=p;}}
                if(ti<0)break;
                matched[ti]=true;consumed[pi]=true;
                var tr=tracks[ti];tr.missed=0;
                Vector2 pos=Vector2.Lerp(tr.contact.pixel,points[pi],s.smoothing);
                if((pos-tr.contact.pixel).sqrMagnitude>.01f){tr.contact.pixel=pos;Move?.Invoke(tr.contact);}
            }
            for(int i=tracks.Count-1;i>=0;i--)if(!matched[i]&&++tracks[i].missed>s.missedFrames){Up?.Invoke(tracks[i].contact);tracks.RemoveAt(i);}
            for(int i=0;i<points.Count&&tracks.Count<s.maxTouches;i++)if(!consumed[i])
            {var tr=new Track{contact=new Contact(nextId++,points[i])};tracks.Add(tr);Down?.Invoke(tr.contact);}
            Active.Clear();foreach(var t in tracks)Active.Add(t.contact);
        }
    }
}

// LidarOutputRouter.cs (merged into this file)
namespace LidarA1
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using UnityEngine;

    [Serializable] public sealed class OutputRegion
    {
        public int display;
        public Vector2[] corners = Array.Empty<Vector2>();
    }
    [Serializable] public sealed class OutputLayout
    {
        public string mode = "extended";
        public int[] displays = new[] { 0 };
        // Legacy JSON/old optional helper compatibility; direct output always disables this.
        public bool throughProjection;
        public OutputRegion[] regions = Array.Empty<OutputRegion>();
    }

    // Coordinates use the configured per-display reference size. Extended and
    // independent use one horizontal logical atlas; duplicate uses a single tile.
    internal sealed class LidarOutputRouter
    {
        internal const int MaxDisplays = 8;
        internal readonly OutputLayout Layout;
        readonly Homography[] regions;
        internal int Count => Layout.displays.Length;
        internal bool Independent => Layout.mode == "independent";
        internal bool Duplicate => Layout.mode == "duplicate";
        internal int TileCount => Duplicate ? 1 : Count;
        internal int Width(Settings s) => s.outputWidth * TileCount;
        internal Vector2 Size(Settings s) => new Vector2(Width(s), s.outputHeight);

        internal LidarOutputRouter(OutputLayout layout, int available)
        {
            if (layout == null || (layout.mode != "extended" && layout.mode != "duplicate" && layout.mode != "independent") ||
                layout.displays == null || layout.displays.Length < 1 || layout.displays.Length > MaxDisplays ||
                layout.regions == null || layout.regions.Length > MaxDisplays)
                throw new IOException("Invalid output layout");
            layout.throughProjection = false;
            var ids = new HashSet<int>();
            foreach (int display in layout.displays)
                if (display < 0 || display >= available || !ids.Add(display))
                    throw new IOException("Select distinct available displays");
            var regionIds = new HashSet<int>();
            foreach (var r in layout.regions)
            {
                if (r == null || r.display < 0 || r.display >= MaxDisplays ||
                    !regionIds.Add(r.display) || r.corners == null ||
                    (r.corners.Length != 0 && r.corners.Length != 4))
                    throw new IOException("Invalid display region");
                if (r.corners.Length == 4 && !Homography.TryCreate(r.corners, out _))
                    throw new IOException("Invalid region calibration (TL, TR, BR, BL)");
                foreach (var p in r.corners)
                    if (Mathf.Abs(p.x) > 100000 || Mathf.Abs(p.y) > 100000)
                        throw new IOException("Region coordinates exceed limit");
            }
            Layout = layout;
            regions = new Homography[Count];
            for (int i = 0; i < Count; i++)
            {
                var reg = Array.Find(layout.regions, r => r.display == layout.displays[i]);
                if (reg != null && reg.corners.Length == 4) Homography.TryCreate(reg.corners, out regions[i]);
            }
        }
        // A previously saved layout may reference unplugged displays. Fall back
        // to remaining real displays without discarding the sensor configuration.
        internal static OutputLayout Recover(OutputLayout l, int legacy, int available)
        {
            available = Math.Max(1, Math.Min(MaxDisplays, available));
            if (l == null) l = new OutputLayout { displays = new[] { Mathf.Clamp(legacy, 0, available - 1) } };
            var valid = new List<int>();
            foreach (var d in l.displays ?? Array.Empty<int>())
                if (d >= 0 && d < available && !valid.Contains(d)) valid.Add(d);
            if (valid.Count == 0) valid.Add(Mathf.Clamp(legacy, 0, available - 1));
            l.displays = valid.ToArray();
            l.regions = l.regions ?? Array.Empty<OutputRegion>();
            l.throughProjection = false;
            return l;
        }
        static bool Unit(Vector2 p) => !float.IsNaN(p.x) && !float.IsNaN(p.y) &&
            p.x >= -.01f && p.x <= 1920.01f && p.y >= -.01f && p.y <= 1080.01f;
        internal bool TryMapIndependent(Settings s, Vector2 mm, out Vector2 pixel)
        {
            pixel = default;
            for (int i = 0; i < Count; i++)
            {
                if (regions[i] == null || !regions[i].Map(mm, out var p) || !Unit(p)) continue;
                // If calibrated polygons overlap, the first selected display wins.
                float u = Mathf.Clamp01(p.x / 1920f), v = Mathf.Clamp01(p.y / 1080f);
                if (s.flipOutputX) u = 1 - u;
                if (s.flipOutputY) v = 1 - v;
                // Retain the region identity at the exact right boundary of a tile.
                pixel = new Vector2(i * s.outputWidth + Mathf.Min(u * s.outputWidth, s.outputWidth - .01f), v * s.outputHeight);
                return true;
            }
            return false;
        }
        internal bool TryMap(Settings s, Homography h, Vector2 mm, out Vector2 pixel)
        {
            if (Independent) return TryMapIndependent(s, mm, out pixel);
            pixel = default;
            if (!s.Contains(mm)) return false;
            Vector2 p;
            if (s.useHomography && h != null) { if (!h.Map(mm, out p)) return false; }
            else p = s.AutoMap(mm);
            if (!Unit(p)) return false;
            float u = Mathf.Clamp01(p.x / 1920f), v = Mathf.Clamp01(p.y / 1080f);
            if (s.flipOutputX) u = 1 - u;
            if (s.flipOutputY) v = 1 - v;
            pixel = new Vector2(u * Width(s), v * s.outputHeight);
            return true;
        }

        internal int TileFor(float x, float width) =>
            Duplicate ? 0 : Mathf.Clamp(Mathf.FloorToInt(x / Mathf.Max(1, width)), 0, Count - 1);

        // Geometry for direct overlays; the extended marker can straddle a seam.
        internal bool LocalPosition(Vector2 point, int tile, Vector2 tileSize, float radius, out Vector2 local)
        {
            local = new Vector2(point.x - (Duplicate ? 0 : tile * tileSize.x), point.y);
            if (Independent && TileFor(point.x, tileSize.x) != tile) return false;
            if (Duplicate || Independent) return true;
            return local.x >= -radius && local.x <= tileSize.x + radius;
        }
    }
}
