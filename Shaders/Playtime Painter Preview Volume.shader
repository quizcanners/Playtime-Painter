Shader "Playtime Painter/Editor/Preview/Volume" {
	Properties{
		_qcPp_PreviewTex("Base (RGB)", 2D) = "white" { }
		VOLUME_H_SLICES("Baked Shadow Slices", Vector) = (0,0,0,0)
		VOLUME_POSITION_N_SIZE("Volume Position & Size", Vector) = (0,0,0,0)
	}

	Category{

		Tags{
			"Queue" = "Geometry"
			"RenderType" = "Opaque"
		}

		ColorMask RGBA
		Cull off

		SubShader{
			Pass{

				CGPROGRAM

				#pragma multi_compile  PREVIEW_RGB PREVIEW_ALPHA
				#pragma multi_compile  BLIT_MODE_ALPHABLEND BLIT_MODE_ADD BLIT_MODE_SUBTRACT BLIT_MODE_COPY

				#pragma vertex vert
				#pragma fragment frag

				#include "PlaytimePainter cg.cginc"

				sampler2D _qcPp_PreviewTex;
				float4 _qcPp_PreviewTex_ST;
				float4 _qcPp_PreviewTex_TexelSize;
				float4 VOLUME_H_SLICES;
				float4 VOLUME_POSITION_N_SIZE;

				struct v2f {
					float4 pos : POSITION;
					float2 texcoord : TEXCOORD0;
					float3 worldPos : TEXCOORD1;
				};

				v2f vert(appdata_full v) {
					v2f o;
					o.pos = UnityObjectToClipPos(v.vertex);

					o.texcoord = TRANSFORM_TEX(v.texcoord.xy, _qcPp_PreviewTex);
					
					o.worldPos = mul(unity_ObjectToWorld, v.vertex);

					return o;
				}

				float2 VolumeSliceUV(float2 uv, float slice) {
					float row = floor(slice * VOLUME_H_SLICES.w);
					float column = slice - row * VOLUME_H_SLICES.x;
					return (float2(column, row) + uv) * VOLUME_H_SLICES.w;
				}

				float4 SamplePackedVolume(sampler2D volume, float3 worldPos) {
					float3 localPos = (worldPos - VOLUME_POSITION_N_SIZE.xyz) / max(VOLUME_POSITION_N_SIZE.w, 0.000001);
					float2 uv = saturate((localPos.xz + VOLUME_H_SLICES.y) * VOLUME_H_SLICES.z);
					float maxSlice = VOLUME_H_SLICES.x * VOLUME_H_SLICES.x - 1;
					float height = clamp(localPos.y, 0, maxSlice);
					float lower = floor(height);
					float2 uv0 = VolumeSliceUV(uv, lower);
					float2 uv1 = VolumeSliceUV(uv, min(lower + 1, maxSlice));
					return lerp(tex2Dlod(volume, float4(uv0, 0, 0)), tex2Dlod(volume, float4(uv1, 0, 0)), frac(height));
				}

				float4 frag(v2f i) : COLOR{

					float dist = length(i.worldPos.xyz - _WorldSpaceCameraPos.xyz);

					float srcAlpha = 1;

					#if BLIT_MODE_COPY
					_qcPp_brushColor = SamplePackedVolume(_qcPp_SourceTexture, i.worldPos);
					srcAlpha = _qcPp_brushColor.a;
					#endif

					float4 col = 0;
					float alpha = 1;

					alpha *= checkersFromWorldPosition(i.worldPos.xyz,dist);

					col = SamplePackedVolume(_qcPp_PreviewTex, i.worldPos);

					alpha *= saturate(positionToAlpha(i.worldPos));

					float differentColor = min(0.5, (abs(col.g - _qcPp_brushColor.g) + abs(col.r - _qcPp_brushColor.r) + abs(col.b - _qcPp_brushColor.b)) * 8);

					_qcPp_brushColor = _qcPp_brushColor * (differentColor + 0.5);

					#if PREVIEW_SAMPLING_DISPLACEMENT

					float resX = (i.texcoord.x + (col.r - 0.5) * 2);
					float resY = (i.texcoord.y + (col.g - 0.5) * 2);

					float edge = abs(0.5 - ((resX*_qcPp_brushSamplingDisplacement.z) % 1)) + abs(0.5 - (resY*_qcPp_brushSamplingDisplacement.w) % 1);

					float distX = (resX - _qcPp_brushSamplingDisplacement.x);
					float distY = (resY - _qcPp_brushSamplingDisplacement.y);
					col.rgb = saturate(1 - sqrt(distX*distX + distY * distY) * 8) + saturate(edge);

					#endif

					#if PREVIEW_ALPHA
					col = col * _qcPp_brushMask + 0.5*(1 - _qcPp_brushMask) + col.a*_qcPp_brushMask.a; //  col.a;
					#endif

					#if BLIT_MODE_ALPHABLEND || BLIT_MODE_COPY
						col = AlphaBlitOpaquePreview(alpha, _qcPp_brushColor,  i.texcoord.xy , col, srcAlpha);
					#endif

					#if BLIT_MODE_ADD
						col = addWithDestBufferPreview(alpha*0.4, _qcPp_brushColor,  i.texcoord.xy, col, srcAlpha);
					#endif

					#if BLIT_MODE_SUBTRACT
						col = subtractFromDestBufferPreview(alpha*0.4, _qcPp_brushColor,  i.texcoord.xy, col);
					#endif

					return col;

				}
				ENDCG
			}
			UsePass "Legacy Shaders/VertexLit/SHADOWCASTER"
		}
	}
}