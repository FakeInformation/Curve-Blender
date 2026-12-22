Shader "ScreenTools/ProjectionCrop" {
 Properties { _MainTex("Source",2D)="black"{} _Crop("Crop",Vector)=(0,0,1,1) _Brightness("Brightness",Float)=1 _Gamma("Gamma",Float)=1 _FlipX("Flip X",Float)=0 _FlipY("Flip Y",Float)=0 _Blackout("Blackout",Float)=0 _Test("Test",Float)=0 _Left("Left",Float)=0 _Right("Right",Float)=0 _Top("Top",Float)=0 _Bottom("Bottom",Float)=0 _BlendPower("Blend Power",Float)=1 _BlendGamma("Blend Gamma",Float)=1 _RGB("RGB",Vector)=(1,1,1,0) _BlackLevel("Black Level Lift",Float)=0 _Identify("Identify",Float)=0 _Id("ID",Float)=1 }
 SubShader { Tags { "RenderType"="Opaque" } Cull Off ZWrite Off ZTest Always
 Pass { CGPROGRAM
 #pragma vertex vert
 #pragma fragment frag
 #pragma target 3.0
 #include "UnityCG.cginc"
 sampler2D _MainTex; float4 _MainTex_TexelSize; float4 _Crop; float _Brightness,_Gamma,_FlipX,_FlipY,_Blackout,_Test,_Left,_Right,_Identify,_Id;
 float _Top,_Bottom,_BlendPower,_BlendGamma,_BlackLevel; float4 _RGB;
 float fade(float d,float w){if(w<=0)return 1;float t=saturate(d/w);float a=pow(t,_BlendPower),b=pow(1-t,_BlendPower);return a/max(a+b,.00001);}
 struct appdata {float4 vertex:POSITION;float2 uv:TEXCOORD0;};
 struct v2f {float4 pos:SV_POSITION;float2 uv:TEXCOORD0;};
 v2f vert(appdata v){v2f o;o.pos=UnityObjectToClipPos(v.vertex);o.uv=v.uv;return o;}
float glyphCode(float index) {
 if(index < 0.5) return 29850.0;
 if(index < 1.5) return 29671.0;
 if(index < 2.5) return 31207.0;
 if(index < 3.5) return 18925.0;
 if(index < 4.5) return 31183.0;
 if(index < 5.5) return 31695.0;
 if(index < 6.5) return 9383.0;
 if(index < 7.5) return 31727.0;
 if(index < 8.5) return 31215.0;
 if(index < 9.5) return 1040.0;
 if(index < 10.5) return 5136.0;
 if(index < 11.5) return 17492.0;
 if(index < 12.5) return 3640.0;
 if(index < 13.5) return 5393.0;
 if(index < 14.5) return 8615.0;
 if(index < 15.5) return 29679.0;
 if(index < 16.5) return 23530.0;
 if(index < 17.5) return 15083.0;
 if(index < 18.5) return 29263.0;
 if(index < 19.5) return 15211.0;
 if(index < 20.5) return 29391.0;
 if(index < 21.5) return 4815.0;
 if(index < 22.5) return 31567.0;
 if(index < 23.5) return 23533.0;
 if(index < 24.5) return 29847.0;
 if(index < 25.5) return 31524.0;
 if(index < 26.5) return 23277.0;
 if(index < 27.5) return 29257.0;
 if(index < 28.5) return 23549.0;
 if(index < 29.5) return 24573.0;
 if(index < 30.5) return 31599.0;
 if(index < 31.5) return 4843.0;
 return 0.0;
}
float glyphInk(float code, float2 q) {
 if(q.x<0.0 || q.y<0.0 || q.x>=1.0 || q.y>=1.0) return 0.0;
 float2 pixel=floor(q*float2(3.0,5.0));
 return fmod(floor(code/exp2(pixel.y*3.0+pixel.x)),2.0);
}
float3 mappingGrid(float2 uv) {
 float2 count=max(float2(1.0,1.0),floor(abs(_MainTex_TexelSize.zw)/64.0+0.5));
 float2 pos=min(float2(saturate(uv.x),1.0-saturate(uv.y))*count,count-0.0001);
 float2 cell=floor(pos), local=frac(pos);
 float hue=saturate(uv.x)*0.88;
 float3 rgb=saturate(abs(frac(hue+float3(0.0,0.666667,0.333333))*6.0-3.0)-1.0);
 float3 col=lerp(float3(0.12,0.12,0.12),rgb,0.38);
 col*=lerp(0.85,1.12,fmod(cell.x+cell.y,2.0));
 float2 subDist=abs(frac(pos*4.0+0.5)-0.5);
 float2 mainDist=abs(frac(pos+0.5)-0.5);
 float fineMask=1.0-step(0.035,min(subDist.x,subDist.y));
 float majorMask=1.0-step(0.018,min(mainDist.x,mainDist.y));
 col=lerp(col,float3(1,1,1),fineMask*0.12);
 col=lerp(col,float3(1,1,1),majorMask*0.35);
 float rowCode=glyphCode(16.0+fmod(count.y-1.0-cell.y,16.0));
 float colCode=glyphCode(fmod(cell.x,32.0));
 float2 q1=(local-float2(0.20,0.27))/float2(0.25,0.46);
 float2 q2=(local-float2(0.55,0.27))/float2(0.25,0.46);
 float ink=max(glyphInk(rowCode,q1),glyphInk(colCode,q2));
 return lerp(col,float3(1,1,1),ink);
}
 fixed4 frag(v2f i):SV_Target {float2 uv=i.uv;float2 p=lerp(uv,1-uv,float2(_FlipX,_FlipY));float3 c=tex2D(_MainTex,_Crop.xy+p*_Crop.zw).rgb; if(_Test>.5)c=mappingGrid(_Crop.xy+p*_Crop.zw);if(_Identify>.5)c=frac(float3(.27,.49,.73)*_Id);c=pow(max(c,0),1/max(.1,_Gamma))*_Brightness; float weight=fade(uv.x,_Left)*fade(1-uv.x,_Right)*fade(1-uv.y,_Top)*fade(uv.y,_Bottom); c=saturate(c*_RGB.rgb+_BlackLevel)*pow(weight,1/max(.1,_BlendGamma));return fixed4(c*(1-step(.5,_Blackout)),1);}
 ENDCG } } }
