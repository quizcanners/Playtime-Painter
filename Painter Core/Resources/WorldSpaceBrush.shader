Shader "Hidden/Playtime Painter/World Space Brush"
{
    SubShader
    {
        Pass
        {
            Cull Off
            ZTest Always
            ZWrite Off

            HLSLPROGRAM
            #pragma target 3.0
            #pragma vertex Vert
            #pragma fragment Frag
            #include "UnityCG.cginc"

            sampler2D _Previous;
            float4 _TextureST;
            float4 _BrushStart;
            float4 _BrushSegment;
            float4 _BrushColor;
            float _InverseRadius;

            struct Attributes
            {
                float4 position : POSITION;
                float2 uv : TEXCOORD0;
            };

            struct Varyings
            {
                float4 position : SV_POSITION;
                float3 world : TEXCOORD0;
                float2 uv : TEXCOORD1;
            };

            Varyings Vert(Attributes input)
            {
                Varyings output;
                output.uv = input.uv * _TextureST.xy + _TextureST.zw;
                float2 rasterUv = output.uv;
                #if UNITY_UV_STARTS_AT_TOP
                    rasterUv.y = 1.0 - rasterUv.y;
                #endif
                output.position = float4(rasterUv * 2.0 - 1.0, 0.0, 1.0);
                output.world = mul(unity_ObjectToWorld, input.position).xyz;
                return output;
            }

            float4 Frag(Varyings input) : SV_Target
            {
                float3 delta = input.world - _BrushStart.xyz;
                float t = saturate(dot(delta, _BrushSegment.xyz) * _BrushSegment.w);
                float coverage = saturate(1.0 - length(delta - t * _BrushSegment.xyz) * _InverseRadius);
                clip(coverage - 0.0001);
                float4 previous = tex2D(_Previous, input.uv);
                return lerp(previous, float4(_BrushColor.rgb, 1.0), coverage * _BrushColor.a);
            }
            ENDHLSL
        }
    }
}
