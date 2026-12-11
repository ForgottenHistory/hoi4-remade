// GAME: HOI4's victory point map icons and names (Hoi4VictoryPointIcons). Like Hoi4/UnitCounter, each quad's four
// vertices sit at the victory point's spot on the map plane; the vertex shader lifts it to the terrain height and
// stands the quad up on it, facing the camera, at a fixed size in screen pixels (HOI4's interface widgets do not
// scale with the zoom). Each quad also carries the camera height it shows below (TEXCOORD2.x, map px above the
// look-at point, as the camera style's height): HOI4 hides names and icons by the camera's height, each its own
// cut-off, and pops them with no fade. Zooming then needs no rebuild.
Shader "Hoi4/VictoryPoint"
{
    Properties
    {
        _MainTex ("Atlas", 2D) = "white" {}
        _HeightmapTexture ("Heightmap", 2D) = "gray" {}
        _HeightScale ("Height Scale", Float) = 10.0
        _MapWorldBounds ("Map World Bounds (min x, min z, size x, size z)", Vector) = (-5, -5, 10, 10)
        _VpParams ("Pixel scale, world per map px, lift", Vector) = (1.29, 0.1, 0, 0)
    }

    SubShader
    {
        Tags
        {
            "RenderType" = "Transparent"
            "Queue" = "Transparent+100"
            "RenderPipeline" = "UniversalPipeline"
            "IgnoreProjector" = "True"
        }

        Pass
        {
            Tags { "LightMode" = "UniversalForward" }
            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off
            ZTest Always
            Cull Off

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            TEXTURE2D(_MainTex);
            SAMPLER(sampler_MainTex);
            TEXTURE2D(_HeightmapTexture);
            SAMPLER(sampler_HeightmapTexture);

            CBUFFER_START(UnityPerMaterial)
                float4 _MainTex_ST;
                float4 _HeightmapTexture_ST;
                float _HeightScale;
                float4 _MapWorldBounds;
                float4 _VpParams;
            CBUFFER_END

            struct Attributes
            {
                float3 positionOS : POSITION;  // the spot on the map plane (world)
                float2 uv : TEXCOORD0;         // atlas uv
                float2 offset : TEXCOORD1;     // corner offset from the spot, interface pixels (x right, y up)
                float2 cutoff : TEXCOORD2;     // x: shown while the camera is below this height (map px)
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
            };

            float TerrainHeight(float3 posWS)
            {
                float2 terrainUV = (posWS.xz - _MapWorldBounds.xy) / _MapWorldBounds.zw;
                float2 heightUV = TRANSFORM_TEX(float2(terrainUV.x, 1.0 - terrainUV.y), _HeightmapTexture);
                float h = SAMPLE_TEXTURE2D_LOD(_HeightmapTexture, sampler_HeightmapTexture, heightUV, 0).r;
                return (h - 0.5) * _HeightScale;
            }

            Varyings vert(Attributes input)
            {
                Varyings output;
                output.uv = input.uv;
                // the camera's height above the map plane (the look-at point's), map px: the camera style's height
                float cameraHeight = _WorldSpaceCameraPos.y / max(_VpParams.y, 1e-6);
                if (cameraHeight >= input.cutoff.x)
                {
                    output.positionCS = float4(0, 0, -2, 1); // past the cut-off: outside the clip volume
                    return output;
                }
                float3 anchor = input.positionOS;
                anchor.y = TerrainHeight(anchor) + _VpParams.z;
                float4 cs = TransformWorldToHClip(anchor);
                float worldPerScreenPx = 2.0 * max(cs.w, 1e-3) / (abs(UNITY_MATRIX_P[1][1]) * _ScreenParams.y);
                float2 pixels = input.offset * _VpParams.x;
                float3 camRight = UNITY_MATRIX_V[0].xyz;
                float3 camUp = UNITY_MATRIX_V[1].xyz;
                float3 corner = anchor + (camRight * pixels.x + camUp * pixels.y) * worldPerScreenPx;
                cs = TransformWorldToHClip(corner);
                if (cs.w <= 0.0) cs = float4(0, 0, -2, 1); // behind the camera
                output.positionCS = cs;
                return output;
            }

            half4 frag(Varyings input) : SV_Target
            {
                half4 c = SAMPLE_TEXTURE2D(_MainTex, sampler_MainTex, input.uv);
                clip(c.a - 0.002);
                return c;
            }
            ENDHLSL
        }
    }
}
