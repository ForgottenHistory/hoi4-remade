Shader "Hoi4/DmzLine"
{
    // GAME: the outline of a demilitarized zone (border class "dmz", Hoi4BorderClassifier / Hoi4DemilitarizedZones),
    // the engine's mesh line pass (Archon BorderMeshCore.hlsl) with its own fragment: a red core with a soft dark red
    // halo out to the strip's edges, pulsing from thin and dim to thick and bright (~2.4 s, real time: it pulses while
    // the game is paused). Drawn in place of the borders there, and not darkened at night (it glows).
    // Named by the visual style's borders.dmz (shader: "Hoi4/DmzLine"); colour = the core's colour.
    // Prototype: Tools/prototypes/dmz/dmz_outline.py
    // Properties and pass state: as Archon/BorderMesh.
    Properties
    {
        _BorderTex ("Border Texture (U along, V across)", 2D) = "white" {}
        _BorderUseTexture ("Use Texture", Float) = 0
        _BorderTexAlphaOnly ("Texture Alpha Only", Float) = 0
        _BorderSoftness ("Softness", Float) = 0
        [Enum(UnityEngine.Rendering.BlendMode)] _BorderSrcBlend ("Src Blend", Float) = 5
        [Enum(UnityEngine.Rendering.BlendMode)] _BorderDstBlend ("Dst Blend", Float) = 10
        [Enum(UnityEngine.Rendering.BlendOp)] _BorderBlendOp ("Blend Op", Float) = 0
        _BorderPremultiply ("Premultiply Output", Float) = 0
        _BorderColor ("Color", Color) = (1, 0.22, 0.18, 1)
        _BorderColorSource ("Color Source", Float) = 0
        _BorderWidth ("Width (map px)", Float) = 3
        _BorderWidthPerLevel ("Extra Width per Level (map px)", Float) = 0
        _BorderMinScreenWidth ("Min Width (screen px)", Float) = 1
        _BorderTile ("Texture Repeats per Map Pixel", Float) = 0.4
        _BorderScroll ("Texture Repeats per Second along the Line", Float) = 0
        _BorderFade ("Fade", Vector) = (0, 0, 0, 0)
        _HeightmapTexture ("Heightmap", 2D) = "gray" {}
        _HeightScale ("Height Scale", Float) = 10.0
    }

    SubShader
    {
        Tags
        {
            "RenderType" = "Transparent"
            "Queue" = "Transparent-100"
            "RenderPipeline" = "UniversalPipeline"
        }

        Pass
        {
            Name "BorderMesh"

            Blend [_BorderSrcBlend] [_BorderDstBlend]
            BlendOp [_BorderBlendOp]
            ZWrite Off
            ZTest LEqual  // hills hide the lines behind them (BorderMeshCore pulls the strip toward the camera)
            Cull Off

            HLSLPROGRAM
            #pragma vertex ArchonBorderMeshVert
            #pragma fragment Hoi4DmzFrag

            #include "Assets/Archon-Engine/Shaders/Includes/BorderMeshCore.hlsl"

            half4 Hoi4DmzFrag(Varyings input) : SV_Target
            {
                float across = abs(input.uv.y - 0.5) * 2.0;           // 0 on the border, 1 at the strip's edges
                float pulse = 0.5 - 0.5 * cos(_Time.y * 2.6);
                float coreWidth = lerp(0.16, 0.34, pulse);             // share of the half width (strip 3 map px:
                float strength = lerp(0.75, 1.0, pulse);               // ~0.5 to ~1 map px across the core)
                float c = across / coreWidth;
                float core = exp(-c * c) * strength;
                float aa = fwidth(across);                             // keep the thin core from aliasing
                core = max(core, saturate(1.0 - across / max(aa, 1e-4)) * strength);
                float edge = 1.0 - across;
                float halo = edge * edge * lerp(0.35, 0.55, pulse);

                float3 red = _BorderColor.rgb;
                float3 haloColour = red * 0.28;
                float alpha = core + halo * (1.0 - core);
                float3 rgb = (red * core + haloColour * halo * (1.0 - core)) / max(alpha, 1e-4);
                return half4(rgb, saturate(alpha * _BorderColor.a * input.fade));
            }
            ENDHLSL
        }
    }
}
