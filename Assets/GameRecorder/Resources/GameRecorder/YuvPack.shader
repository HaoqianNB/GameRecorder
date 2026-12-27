// GameRecorder: converts an RGB frame into tightly packed YUV 4:2:0 (BT.709, limited range)
// stored in an RGBA32 render texture of size (W/4) x (H*3/2).
// Each output texel holds 4 consecutive bytes of the final buffer, so after readback the
// bytes are exactly an NV12 or I420 frame (first row in memory = top row of the video).
//
// Layout (byte view, W x H video):
//   rows [0, H)        : Y plane, W bytes per row
//   NV12 rows [H, 1.5H): interleaved U,V, W bytes per row (W/2 chroma samples)
//   I420 rows [H, 1.5H): U plane (W/2 x H/2) then V plane (W/2 x H/2), packed contiguously
//
// Requirements: W divisible by 8, H divisible by 4. Source texture must be exactly W x H.
Shader "Hidden/GameRecorder/YuvPack"
{
    Properties
    {
        _MainTex ("Source", 2D) = "white" {}
    }
    SubShader
    {
        Cull Off ZWrite Off ZTest Always
        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _OutSize;   // x = video width, y = video height
            float _FlipY;      // 1 = video row 0 comes from v = 1 (standard Unity texture orientation)
            float _Layout;     // 0 = NV12, 1 = I420
            float _ToGamma;    // 1 = source samples are linear, encode to sRGB first

            float3 FetchRGB(float2 uv)
            {
                float3 c = saturate(tex2D(_MainTex, uv).rgb);
                if (_ToGamma > 0.5)
                    c = LinearToGammaSpace(c);
                return saturate(c);
            }

            // row: video row counted from the top (fractional allowed)
            float RowToV(float row)
            {
                float v = row / _OutSize.y;
                return (_FlipY > 0.5) ? (1.0 - v) : v;
            }

            float Luma(float3 c)
            {
                return 0.0627451 + dot(c, float3(0.182586, 0.614231, 0.062007));
            }

            float2 Chroma(float3 c)
            {
                return float2(0.5019608 + dot(c, float3(-0.100644, -0.338572, 0.439216)),
                              0.5019608 + dot(c, float3(0.439216, -0.398942, -0.040274)));
            }

            // chroma sample (cx, cy) on the half resolution grid.
            // Sampling at the shared corner of the 2x2 block lets bilinear filtering average it.
            float2 ChromaAt(float cx, float cy)
            {
                float2 uv = float2((cx * 2.0 + 1.0) / _OutSize.x, RowToV(cy * 2.0 + 1.0));
                return Chroma(FetchRGB(uv));
            }

            float4 frag(v2f_img i) : SV_Target
            {
                float W = _OutSize.x;
                float H = _OutSize.y;
                float px = floor(i.uv.x * (W * 0.25));
                float py = floor(i.uv.y * (H * 1.5));

                if (py < H)
                {
                    float v = RowToV(py + 0.5);
                    float x0 = px * 4.0;
                    return float4(
                        Luma(FetchRGB(float2((x0 + 0.5) / W, v))),
                        Luma(FetchRGB(float2((x0 + 1.5) / W, v))),
                        Luma(FetchRGB(float2((x0 + 2.5) / W, v))),
                        Luma(FetchRGB(float2((x0 + 3.5) / W, v))));
                }

                float cy = py - H;
                if (_Layout < 0.5)
                {
                    // NV12: texel = U0 V0 U1 V1 for chroma columns 2px and 2px+1
                    float2 a = ChromaAt(px * 2.0, cy);
                    float2 b = ChromaAt(px * 2.0 + 1.0, cy);
                    return float4(a.x, a.y, b.x, b.y);
                }

                // I420: first H/4 packed rows are the U plane, next H/4 rows the V plane
                float quarterH = H * 0.25;
                float isV = step(quarterH, cy);
                float r = cy - isV * quarterH;
                float halfW = W * 0.5;
                float byteIndex = r * W + px * 4.0;
                float crow = floor(byteIndex / halfW + 0.5 / halfW);
                float ccol = byteIndex - crow * halfW;
                float2 c0 = ChromaAt(ccol, crow);
                float2 c1 = ChromaAt(ccol + 1.0, crow);
                float2 c2 = ChromaAt(ccol + 2.0, crow);
                float2 c3 = ChromaAt(ccol + 3.0, crow);
                float4 u = float4(c0.x, c1.x, c2.x, c3.x);
                float4 vv = float4(c0.y, c1.y, c2.y, c3.y);
                return lerp(u, vv, isV);
            }
            ENDCG
        }
    }
    Fallback Off
}
