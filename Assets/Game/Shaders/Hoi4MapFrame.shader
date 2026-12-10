Shader "Hoi4/MapFrame"
{
    // GAME: HOI4's map frame (the metal strips past the map's north and south edges, Hoi4MapFrame), shaded as
    // HOI4's pdxmesh.shader PdxMeshBorder: diffuse alpha tested; normal map RRxG (x = g, y = a: toward the image's
    // top, Unity's +v); specular map a = glossiness, g = specular (g^2 * 0.4), b = metalness (1 - (1 - b)^2);
    // ImprovedBlinnPhong with a fixed sun of its own (constants.fxh BORDER_SUN_DIRECTION, BORDER_SUN_INTENSITY) and
    // the map's ambient by normal axis (00_graphics.lua AMBIENT_LIGHT_*, HSV, here as RGB). HOI4's world axes are
    // Unity's (x east, y up, z north). Not darkened at night, as in HOI4. HOI4 lights the diffuse's raw (sRGB)
    // values and shows the result as it is: so does this (the texture is loaded without sRGB decode), and the
    // result is turned linear for our linear rendering, so it shows as in HOI4.
    // Prototype: Tools/prototypes/frame/render_frame.py
    Properties
    {
        _MainTex ("Diffuse", 2D) = "white" {}
        _NormalTex ("Normal (RRxG)", 2D) = "gray" {}
        _SpecTex ("Specular (g spec, b metal, a gloss)", 2D) = "black" {}
        _SunDir ("Sun direction (to the sun)", Vector) = (-0.2, 0.9, 0.1, 0)
        _SunColor ("Sun intensity", Color) = (1.5, 1.5, 1.6, 1)
        _AmbientPosX ("Ambient +x (east)", Color) = (0.192, 0.2, 0.16, 1)
        _AmbientNegX ("Ambient -x (west)", Color) = (0.54, 0.6, 0.564, 1)
        _AmbientPosY ("Ambient +y (up)", Color) = (0, 0, 0, 1)
        _AmbientNegY ("Ambient -y (down)", Color) = (0, 0, 0, 1)
        _AmbientPosZ ("Ambient +z (north)", Color) = (0.739, 0.813, 0.924, 1)
        _AmbientNegZ ("Ambient -z (south)", Color) = (0.81, 0.873, 0.9, 1)
        _Exposure ("Exposure", Float) = 1
    }

    SubShader
    {
        Tags { "RenderType" = "Opaque" "Queue" = "Transparent-53" "RenderPipeline" = "UniversalPipeline" }

        Pass
        {
            Name "MapFrame"
            ZWrite On
            ZTest LEqual
            Cull Off

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Color.hlsl"

            TEXTURE2D(_MainTex);   SAMPLER(sampler_MainTex);
            TEXTURE2D(_NormalTex); SAMPLER(sampler_NormalTex);
            TEXTURE2D(_SpecTex);   SAMPLER(sampler_SpecTex);

            CBUFFER_START(UnityPerMaterial)
                float4 _MainTex_ST;
                float4 _SunDir;
                float4 _SunColor;
                float4 _AmbientPosX, _AmbientNegX, _AmbientPosY, _AmbientNegY, _AmbientPosZ, _AmbientNegZ;
                float _Exposure;
            CBUFFER_END

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS : NORMAL;
                float4 tangentOS : TANGENT;
                float2 uv : TEXCOORD0;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float3 normalWS : TEXCOORD1;
                float4 tangentWS : TEXCOORD2;
                float2 uv : TEXCOORD3;
            };

            Varyings vert(Attributes input)
            {
                Varyings o;
                o.positionWS = TransformObjectToWorld(input.positionOS.xyz);
                o.positionCS = TransformWorldToHClip(o.positionWS);
                o.normalWS = TransformObjectToWorldNormal(input.normalOS);
                o.tangentWS = float4(TransformObjectToWorldDir(input.tangentOS.xyz), input.tangentOS.w * GetOddNegativeScale());
                o.uv = input.uv;
                return o;
            }

            half4 frag(Varyings input) : SV_Target
            {
                float4 diffuse = SAMPLE_TEXTURE2D(_MainTex, sampler_MainTex, input.uv);
                clip(diffuse.a - 0.5);
                float4 props = SAMPLE_TEXTURE2D(_SpecTex, sampler_SpecTex, input.uv);
                float4 nm = SAMPLE_TEXTURE2D(_NormalTex, sampler_NormalTex, input.uv);
                float3 ts = float3(nm.g * 2.0 - 1.0, nm.a * 2.0 - 1.0, 0.0);
                ts.z = sqrt(saturate(1.0 - dot(ts.xy, ts.xy)));

                float3 n = normalize(input.normalWS);
                float3 t = normalize(input.tangentWS.xyz - n * dot(input.tangentWS.xyz, n));
                float3 bt = cross(n, t) * input.tangentWS.w;
                float3 normal = normalize(ts.x * t + ts.y * bt + ts.z * n);

                float gloss = props.a;
                float power = exp2(11.0 * gloss);
                float spec = props.g * props.g * 0.4;
                float metal = 1.0 - (1.0 - props.b) * (1.0 - props.b);
                float3 albedo = lerp(diffuse.rgb, 0.0, metal);
                float3 specColor = lerp(spec.xxx, diffuse.rgb, metal);

                float3 toLight = normalize(_SunDir.xyz);
                float3 toCamera = GetWorldSpaceNormalizeViewDir(input.positionWS);
                float3 h = normalize(toCamera + toLight);
                float ndl = saturate(dot(normal, toLight));
                float ndh = saturate(dot(normal, h));
                float3 fresnel = specColor + (1.0 - specColor) * pow(1.0 - saturate(dot(toLight, h)), 5.0);
                float3 specular = (power + 2.0) / 8.0 * pow(ndh, power) * fresnel * _SunColor.rgb * ndl;

                float3 sq = normal * normal;
                float3 ambient = sq.x * (normal.x < 0 ? _AmbientNegX.rgb : _AmbientPosX.rgb)
                               + sq.y * (normal.y < 0 ? _AmbientNegY.rgb : _AmbientPosY.rgb)
                               + sq.z * (normal.z < 0 ? _AmbientNegZ.rgb : _AmbientPosZ.rgb);
                float3 rgb = (ambient + _SunColor.rgb * ndl) * albedo + specular;
                return half4(SRGBToLinear(saturate(rgb * _Exposure)), 1.0);
            }
            ENDHLSL
        }
    }
}
