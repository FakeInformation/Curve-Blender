using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace LidarA1
{
    public struct Sample
    {
        public float angle, mm;
        public int quality;
        public bool start;
    }

    public static class Protocol
    {
        public static readonly byte[] Descriptor = {0xA5,0x5A,5,0,0,0x40,0x81};
        public static bool Decode(byte[] b, int i, out Sample s)
        {
            s = default;
            int flags = b[i] & 3;
            if ((flags != 1 && flags != 2) || (b[i+1]&1)==0) return false;
            int q6 = (b[i+1] | b[i+2]<<8)>>1;
            if (q6 >= 360*64) return false;
            s.start = flags==1;
            s.quality = b[i]>>2;
            s.angle = q6/64f;
            s.mm = (b[i+3] | b[i+4]<<8)/4f;
            return true;
        }
    }

    // Direct Windows USB virtual COM port; no external DLL, SDK or bridge.
    // All blocking I/O happens on a background thread.
    public sealed class RPLidarSerial : IDisposable
    {
        readonly object gate = new object();
        Thread worker;
        volatile bool stop;
        string status="Disconnected";
        Sample[] latest;
        int sequence;
        public string Status { get { lock(gate) return status; } }
        public bool Running => worker != null && worker.IsAlive;
        void State(string s) { lock(gate) status=s; }
        public static string[] Ports()
        {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            var result=new List<string>();
            for(int i=1;i<=256;i++) if(QueryDosDevice("COM"+i,new StringBuilder(1024),1024)!=0) result.Add("COM"+i);
            return result.ToArray();
#else
            return Array.Empty<string>();
#endif
        }

        public bool Connect(string port)
        {
            if(Running) return false;
            stop=false; lock(gate){ latest=null; status="Opening "+port; }
            worker=new Thread(()=>Run(port)){IsBackground=true, Name="RPLIDAR A1 UART"};
            worker.Start(); return true;
        }
        public bool TryLatest(ref int seen,out Sample[] scan)
        {
            lock(gate){scan=latest; if(scan==null || seen==sequence)return false; seen=sequence; return true;}
        }
        public void Disconnect(){stop=true; if(Running) State("Stopping...");}
        public void Dispose(){stop=true; if(Running)worker.Join(1800);}

        void Run(string port)
        {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            try
            {
                using(var h=CreateFile(@"\\.\"+port,0xC0000000,0,IntPtr.Zero,3,0,IntPtr.Zero))
                {
                    if(h.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
                    try
                    {
                        var dcb=new DCB{length=(uint)Marshal.SizeOf(typeof(DCB))};
                        Check(GetCommState(h,ref dcb));
                        dcb.baud=115200; dcb.flags=1; dcb.bits=8; dcb.parity=0; dcb.stopBits=0; dcb.xon=17;dcb.xoff=19;
                        Check(SetCommState(h,ref dcb));
                        var timeouts=new Timeouts{interval=uint.MaxValue,readConstant=100,writeConstant=300};
                        Check(SetCommTimeouts(h,ref timeouts));
                        Check(SetupComm(h,32768,4096));
                        Send(h,0x25); Thread.Sleep(100);
                        // A1 USB adapter: inverted DTR, clear starts motor.
                        Check(EscapeCommFunction(h,6));
                        for(int i=0;i<10 && !stop;i++)Thread.Sleep(100);
                        if(stop)throw new OperationCanceledException();
                        Check(PurgeComm(h,0x0008|0x0004));
                        Send(h,0x20);
                        var chunk=new byte[4096];
                        var buffer=new List<byte>(8192);
                        var sw=Stopwatch.StartNew();
                        bool descriptor=false, started=false;
                        long lastFrame=sw.ElapsedMilliseconds;
                        var frame=new List<Sample>(2048);
                        while(!stop)
                        {
                            Check(ReadFile(h,chunk,(uint)chunk.Length,out uint got,IntPtr.Zero));
                            for(int j=0;j<got;j++)buffer.Add(chunk[j]);
                            int offset=0;
                            if(!descriptor)
                            {
                                while(buffer.Count-offset>=7)
                                {
                                    bool ok=true;
                                    for(int k=0;k<7;k++)if(buffer[offset+k]!=Protocol.Descriptor[k]){ok=false;break;}
                                    if(ok){descriptor=true;offset+=7;State("Scanning "+port+" @ 115200");break;}
                                    offset++;
                                }
                                if(!descriptor && sw.ElapsedMilliseconds>5000)throw new Exception("SCAN descriptor timeout. Check COM, motor power and baud.");
                            }
                            if(descriptor)
                            {
                                byte[] data=buffer.ToArray();
                                while(data.Length-offset>=5)
                                {
                                    if(!Protocol.Decode(data,offset,out Sample p))
                                    {
                                        // Drop damaged revolution and resynchronize at a new start flag.
                                        started=false;frame.Clear();offset++;continue;
                                    }
                                    offset+=5;
                                    if(p.start)
                                    {
                                        if(started && frame.Count>=30)
                                        {
                                            lock(gate){latest=frame.ToArray();sequence++;}
                                            lastFrame=sw.ElapsedMilliseconds;
                                        }
                                        frame.Clear();started=true;
                                    }
                                    if(started)
                                    {
                                        frame.Add(p);
                                        if(frame.Count>10000){started=false;frame.Clear();}
                                    }
                                }
                                if(sw.ElapsedMilliseconds-lastFrame>6500)throw new Exception("No complete scans. Check USB power and motor.");
                            }
                            if(offset>0)buffer.RemoveRange(0,offset);
                        }
                    }
                    finally
                    {
                        try{Send(h,0x25);}catch{}
                        try{EscapeCommFunction(h,5);}catch{}
                    }
                }
                State("Disconnected");
            }
            catch(Exception ex){State(stop?"Disconnected":"Error: "+ex.Message);}
            finally{lock(gate)latest=null;}
            if(stop)State("Disconnected");
#else
            State("Windows Editor / Windows Standalone only");
#endif
        }

#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
        static void Check(bool ok){if(!ok)throw new Win32Exception(Marshal.GetLastWin32Error());}
        static void Send(SafeFileHandle h,byte cmd){var b=new byte[]{0xA5,cmd};Check(WriteFile(h,b,2,out uint sent,IntPtr.Zero));if(sent!=2)throw new Exception("Incomplete command");}
        [StructLayout(LayoutKind.Sequential)]
        struct DCB
        {
            public uint length,baud,flags;
            public ushort reserved,xonLim,xoffLim;
            public byte bits,parity,stopBits,xon,xoff,error,eof,evt;
            public ushort reserved1;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct Timeouts { public uint interval,readMultiplier,readConstant,writeMultiplier,writeConstant; }
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern uint QueryDosDevice(string name,StringBuilder target,int max);
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern SafeFileHandle CreateFile(string name,uint access,uint share,IntPtr security,uint disposition,uint flags,IntPtr template);
        [DllImport("kernel32.dll",SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]static extern bool GetCommState(SafeFileHandle h,ref DCB d);
        [DllImport("kernel32.dll",SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]static extern bool SetCommState(SafeFileHandle h,ref DCB d);
        [DllImport("kernel32.dll",SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]static extern bool SetCommTimeouts(SafeFileHandle h,ref Timeouts t);
        [DllImport("kernel32.dll",SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]static extern bool SetupComm(SafeFileHandle h,uint input,uint output);
        [DllImport("kernel32.dll",SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]static extern bool EscapeCommFunction(SafeFileHandle h,uint fn);
        [DllImport("kernel32.dll",SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]static extern bool PurgeComm(SafeFileHandle h,uint flags);
        [DllImport("kernel32.dll",SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]static extern bool ReadFile(SafeFileHandle h,[Out]byte[] b,uint n,out uint read,IntPtr overlapped);
        [DllImport("kernel32.dll",SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]static extern bool WriteFile(SafeFileHandle h,byte[] b,uint n,out uint written,IntPtr overlapped);
#endif
    }
}
