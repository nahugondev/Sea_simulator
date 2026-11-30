// Corals and algae scattered by ReefScatter, drawn with GPU instancing (Graphics.RenderMeshInstanced).
// - Lighting: URP's PBR model (direct sun + ambient + reflections) with screen-space ambient occlusion, plus the
//   same caustics as the rest of the environment. The sun's distance attenuation is forced to 1: URP reads it from
//   per-object data that instanced draws do not fill, which would otherwise remove all direct sunlight.
// - Swaying: algae (and sea fans, a little) bend in the current. The bend grows with height above the base
//   (object-space Y, the model's pivot is at its base) and is applied in world space, the same in every pass.
// - Variation: each instance gets fixed random values from its world position (no extra data): brightness,
//   saturation and hue shift, and its own phase in the current.
Shader "SeaSim/ReefInstanced"
{
    Properties
    {
        [Header(Look)]
        _BaseMap ("Texture", 2D) = "white" {}
        _BaseColor ("Colour", Color) = (1, 1, 1, 1)
        [Toggle(_NORMALMAP)] _UseNormalMap ("Use Normal Map", Float) = 0
        [Normal] _BumpMap ("Normal Map", 2D) = "bump" {}
        _BumpScale ("Normal Strength", Range(0, 2)) = 1
        _Smoothness ("Smoothness", Range(0, 1)) = 0.3
        _TipColor ("Tip Colour (blended in with height)", Color) = (1, 1, 1, 1)
        _TipBlend ("Tip Blend", Range(0, 1)) = 0
        _ColorVariation ("Colour Variation", Range(0, 1)) = 0.5
        _Translucency ("Translucency (light through thin blades)", Range(0, 1)) = 0

        [Header(Rare colour forms)]
        _RareColorA ("Rare Form A Colour", Color) = (0.95, 0.35, 0.45, 1)
        _RareChanceA ("Rare Form A Share", Range(0, 1)) = 0
        _RareColorB ("Rare Form B Colour", Color) = (0.45, 0.95, 0.35, 1)
        _RareChanceB ("Rare Form B Share", Range(0, 1)) = 0
        _RareGlowB ("Rare Form B Glow (fluorescence)", Range(0, 1)) = 0
        _ColorPatchSize ("Same Colour Within (m, 0 = each colony its own)", Float) = 0
        [Enum(UnityEngine.Rendering.CullMode)] _Cull ("Cull", Float) = 2

        [Header(Swaying in the current)]
        _SwayHeight ("Height Of Full Bend (m, object space)", Float) = 1
        _SwayStrength ("Bend At That Height (m)", Float) = 0
        _SwaySpeed ("Speed", Float) = 0.8
        _SwayScale ("Wave Length (m)", Float) = 6
    }

    SubShader
    {
        Tags { "RenderType" = "Opaque" "RenderPipeline" = "UniversalPipeline" "Queue" = "Geometry" }

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

        CBUFFER_START(UnityPerMaterial)
            float4 _BaseMap_ST;
            half4 _BaseColor;
            half4 _TipColor;
            half _BumpScale;
            half _Smoothness;
            half _TipBlend;
            half _ColorVariation;
            half _Translucency;
            half4 _RareColorA;
            half4 _RareColorB;
            half _RareChanceA;
            half _RareChanceB;
            half _RareGlowB;
            float _ColorPatchSize;
            float _SwayHeight;
            float _SwayStrength;
            float _SwaySpeed;
            float _SwayScale;
        CBUFFER_END

        struct Attributes
        {
            float4 positionOS : POSITION;
            float3 normalOS   : NORMAL;
            float4 tangentOS  : TANGENT;
            float2 uv         : TEXCOORD0;
            UNITY_VERTEX_INPUT_INSTANCE_ID
        };

        // Four fixed random values (0..1) from a position (rounded, so stable whatever the draw order).
        float4 RandomAt(float3 key)
        {
            uint3 p = asuint(round(key));
            uint4 h = uint4(p.x, p.y, p.z, p.x ^ p.z) * 747796405u + uint4(2891336453u, 1181783497u, 2654435761u, 374761393u);
            h = ((h >> ((h >> 28u) + 4u)) ^ h) * 277803737u;
            h = (h >> 22u) ^ h;
            return float4(h & 0xFFFFFFu) / 16777216.0;
        }

        // Random values for this instance, from where it stands.
        float4 InstanceRandom()
        {
            return RandomAt(UNITY_MATRIX_M._m03_m13_m23 * 100.0);
        }

        // Random values for this instance's colour: shared by all colonies within the same patch of ground when
        // _ColorPatchSize > 0 (clones of one anemone are identical, so a whole patch has one colour).
        float4 ColorRandom()
        {
            float3 p = UNITY_MATRIX_M._m03_m13_m23;
            return _ColorPatchSize > 0.0 ? RandomAt(floor(p / _ColorPatchSize) + 0.5) : InstanceRandom();
        }

        // 0 at the base, 1 at the height of full bend.
        float SwayWeight(float3 positionOS)
        {
            return saturate(positionOS.y / max(_SwayHeight, 0.01));
        }

        // World-space position after bending in the current: a slow back-and-forth along the current plus a smaller,
        // faster sideways flutter, travelling across the reef so neighbours move together, like a field of grass.
        float3 Sway(float3 positionOS)
        {
            float3 positionWS = TransformObjectToWorld(positionOS);
            if (_SwayStrength <= 0.0) return positionWS;
            float w = SwayWeight(positionOS);
            w *= w; // stiff at the base, supple at the tip
            float phase = InstanceRandom().w * 6.2831853;
            float t = _Time.y * _SwaySpeed;
            float2 travel = positionWS.xz / max(_SwayScale, 0.1);
            float along = sin(t + travel.x + phase) * 0.7 + 0.3;          // the current pushes one way more than back
            float across = sin(t * 2.3 + travel.y * 1.7 + phase * 1.3) * 0.35;
            float2 current = normalize(float2(1.0, 0.35));
            float2 offset = (current * along + float2(-current.y, current.x) * across) * _SwayStrength * w;
            positionWS.xz += offset;
            positionWS.y -= dot(offset, offset) * 0.5 / max(_SwayHeight, 0.01); // bending keeps the length: tips dip
            return positionWS;
        }
        ENDHLSL

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }
            Cull [_Cull]

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH
            #pragma multi_compile_fragment _ _SCREEN_SPACE_OCCLUSION
            #pragma shader_feature_local _NORMALMAP

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #include "../../Water/Shaders/Caustics.hlsl"

            TEXTURE2D(_BaseMap); SAMPLER(sampler_BaseMap);
            TEXTURE2D(_BumpMap); SAMPLER(sampler_BumpMap);

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float3 normalWS   : TEXCOORD1;
                float4 tangentWS  : TEXCOORD2;
                float2 uv         : TEXCOORD3;
                float  height     : TEXCOORD4;
                nointerpolation float4 random : TEXCOORD5;
            };

            // Rotates a colour's hue (radians) around the grey axis.
            half3 HueShift(half3 c, half angle)
            {
                const half3 k = 0.57735;
                half ca = cos(angle), sa = sin(angle);
                return c * ca + cross(k, c) * sa + k * dot(k, c) * (1.0 - ca);
            }

            Varyings vert(Attributes v)
            {
                Varyings o = (Varyings)0;
                UNITY_SETUP_INSTANCE_ID(v);
                o.positionWS = Sway(v.positionOS.xyz);
                o.positionCS = TransformWorldToHClip(o.positionWS);
                VertexNormalInputs n = GetVertexNormalInputs(v.normalOS, v.tangentOS);
                o.normalWS = n.normalWS;
                o.tangentWS = float4(n.tangentWS, v.tangentOS.w * GetOddNegativeScale());
                o.uv = TRANSFORM_TEX(v.uv, _BaseMap);
                o.height = SwayWeight(v.positionOS.xyz);
                o.random = ColorRandom();
                return o;
            }

            half4 frag(Varyings i, bool isFrontFace : SV_IsFrontFace) : SV_Target
            {
                float3 n = normalize(i.normalWS) * (isFrontFace ? 1.0 : -1.0);
            #if defined(_NORMALMAP)
                half3 normalTS = UnpackNormalScale(SAMPLE_TEXTURE2D(_BumpMap, sampler_BumpMap, i.uv), _BumpScale);
                float3 t = normalize(i.tangentWS.xyz);
                float3 b = cross(n, t) * i.tangentWS.w;
                n = normalize(TransformTangentToWorld(normalTS, half3x3(t, b, n)));
            #endif
                float3 viewDir = GetWorldSpaceNormalizeViewDir(i.positionWS);

                half3 albedo = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, i.uv).rgb * _BaseColor.rgb;
                albedo = lerp(albedo, albedo * _TipColor.rgb, _TipBlend * i.height);

                // Rare colour forms (e.g. the rose and the fluorescent green bubble-tip anemones): a share of the
                // colonies get their colour replaced by another one, keeping the texture's shading and its pale marks.
                half rare = frac(i.random.w * 13.7 + i.random.x * 5.3);
                half formA = step(rare, _RareChanceA);
                half formB = step(1.0 - _RareChanceB, rare) * (1.0 - formA);
                half lumBase = dot(albedo, half3(0.299, 0.587, 0.114));
                half pale = saturate((lumBase - 0.7) * 4.0);                    // white rings stay white
                half3 rareColor = formA * _RareColorA.rgb + formB * _RareColorB.rgb;
                albedo = lerp(albedo, lumBase * 1.8 * rareColor, (formA + formB) * (1.0 - pale));
                half3 glow = formB * _RareGlowB * _RareColorB.rgb * lumBase * (1.0 - pale);
                // This colony's own colour: brightness, saturation and hue shifted a little.
                float4 c = i.random * 2.0 - 1.0;
                half k = _ColorVariation;
                half lum = dot(albedo, half3(0.299, 0.587, 0.114));
                albedo = lerp(lum.xxx, albedo, 1.0 + c.y * 0.5 * k);
                albedo = HueShift(albedo, c.z * 0.35 * k);
                albedo = max(albedo * (1.0 + c.x * 0.3 * k), 0.0);

                float2 screenUV = GetNormalizedScreenSpaceUV(i.positionCS);
                half occlusion = 1.0, directOcclusion = 1.0;
            #if defined(_SCREEN_SPACE_OCCLUSION)
                AmbientOcclusionFactor ao = GetScreenSpaceAmbientOcclusion(screenUV);
                occlusion = ao.indirectAmbientOcclusion;
                directOcclusion = ao.directAmbientOcclusion;
            #endif

                BRDFData brdf;
                half alpha = 1.0;
                InitializeBRDFData(albedo, 0.0, half3(0, 0, 0), _Smoothness, alpha, brdf);

                Light sun = GetMainLight(TransformWorldToShadowCoord(i.positionWS));
                sun.distanceAttenuation = 1.0; // see the header: not filled for instanced draws
                sun.shadowAttenuation *= directOcclusion;

                half3 color = GlobalIllumination(brdf, SampleSH(n), occlusion, i.positionWS, n, viewDir);
                color += LightingPhysicallyBased(brdf, sun, n, viewDir);

                // Thin blades let some sunlight through: lit from behind, they glow a little.
                half back = saturate(dot(-n, sun.direction)) * _Translucency;
                color += albedo * sun.color * back * sun.shadowAttenuation * 0.6;

                // Caustics: extra sunlight focused by the surface waves, only where the sun reaches.
                half sunFacing = saturate(dot(n, sun.direction)) + back;
                color += albedo * sun.color * (sunFacing * sun.shadowAttenuation * occlusion) * Caustics(i.positionWS, sun.direction);
                // Fluorescent forms re-emit some of the blue light around them as their own colour.
                color += glow;
                return half4(color, 1);
            }
            ENDHLSL
        }

        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }
            ZWrite On ZTest LEqual ColorMask 0 Cull [_Cull]

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #pragma multi_compile_vertex _ _CASTING_PUNCTUAL_LIGHT_SHADOW

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"

            float3 _LightDirection;
            float3 _LightPosition;

            float4 vert(Attributes v) : SV_POSITION
            {
                UNITY_SETUP_INSTANCE_ID(v);
                float3 positionWS = Sway(v.positionOS.xyz);
                float3 normalWS = TransformObjectToWorldNormal(v.normalOS);
            #if _CASTING_PUNCTUAL_LIGHT_SHADOW
                float3 lightDir = normalize(_LightPosition - positionWS);
            #else
                float3 lightDir = _LightDirection;
            #endif
                float4 positionCS = TransformWorldToHClip(ApplyShadowBias(positionWS, normalWS, lightDir));
            #if UNITY_REVERSED_Z
                positionCS.z = min(positionCS.z, UNITY_NEAR_CLIP_VALUE);
            #else
                positionCS.z = max(positionCS.z, UNITY_NEAR_CLIP_VALUE);
            #endif
                return positionCS;
            }

            half4 frag() : SV_Target { return 0; }
            ENDHLSL
        }

        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode" = "DepthOnly" }
            ZWrite On ColorMask R Cull [_Cull]

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing

            float4 vert(Attributes v) : SV_POSITION
            {
                UNITY_SETUP_INSTANCE_ID(v);
                return TransformWorldToHClip(Sway(v.positionOS.xyz));
            }

            half frag() : SV_Target { return 0; }
            ENDHLSL
        }

        Pass
        {
            Name "DepthNormals"
            Tags { "LightMode" = "DepthNormals" }
            ZWrite On Cull [_Cull]

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 normalWS   : TEXCOORD0;
            };

            Varyings vert(Attributes v)
            {
                Varyings o;
                UNITY_SETUP_INSTANCE_ID(v);
                o.positionCS = TransformWorldToHClip(Sway(v.positionOS.xyz));
                o.normalWS = TransformObjectToWorldNormal(v.normalOS);
                return o;
            }

            half4 frag(Varyings i, bool isFrontFace : SV_IsFrontFace) : SV_Target
            {
                return half4(NormalizeNormalPerPixel(i.normalWS * (isFrontFace ? 1.0 : -1.0)), 0);
            }
            ENDHLSL
        }
    }

    FallBack Off
}
