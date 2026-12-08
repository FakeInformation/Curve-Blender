Shader "ScreenTools/ProjectionCrop" {
 Properties { _MainTex("Source",2D)="black"{} _Crop("Crop",Vector)=(0,0,1,1) _Brightness("Brightness",Float)=1 _Gamma("Gamma",Float)=1 _FlipX("Flip X",Float)=0 _FlipY("Flip Y",Float)=0 _Blackout("Blackout",Float)=0 _Test("Test",Float)=0 _Left("Left",Float)=0 _Right("Right",Float)=0 _Identify("Identify",Float)=0 _Id("ID",Float)=1 }
 SubShader { Tags { "RenderType"="Opaque" } Cull Off ZWrite Off ZTest Always
 Pass { CGPROGRAM
 #pragma vertex vert
 #pragma fragment frag
 #include "UnityCG.cginc"
 sampler2D _MainTex; float4 _Crop; float _Brightness,_Gamma,_FlipX,_FlipY,_Blackout,_Test,_Left,_Right,_Identify,_Id;
 struct appdata {float4 vertex:POSITION;float2 uv:TEXCOORD0;};
 struct v2f {float4 pos:SV_POSITION;float2 uv:TEXCOORD0;};
 v2f vert(appdata v){v2f o;o.pos=UnityObjectToClipPos(v.vertex);o.uv=v.uv;return o;}
 fixed4 frag(v2f i):SV_Target {float2 uv=i.uv;float2 p=lerp(uv,1-uv,float2(_FlipX,_FlipY));float3 c=tex2D(_MainTex,_Crop.xy+p*_Crop.zw).rgb; if(_Test>.5)c=lerp(float3(.15,.15,.15),float3(1,1,1),step(.94,max(frac(uv.x*16),frac(uv.y*9))));if(_Identify>.5)c=frac(float3(.27,.49,.73)*_Id);c=pow(max(c,0),1/max(.1,_Gamma))*_Brightness; c*=min(saturate(uv.x/max(_Left,.00001)),saturate((1-uv.x)/max(_Right,.00001)));return fixed4(c*(1-step(.5,_Blackout)),1);}
 ENDCG } } }
