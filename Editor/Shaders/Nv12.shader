// Converts the captured picture to one NV12 frame for ffmpeg: a single-channel target outWidth wide and outHeight * 3 / 2
// tall, whose rows, read back from row 0, are the luma plane top row first, then the interleaved U,V plane at half
// resolution. BT.709, limited range (Y 16-235, C 16-240), from the display's gamma-encoded values; chroma from the
// average of each 2x2 block.
Shader "Hidden/NgonRecorder/Nv12"
{
    Properties
    {
        _MainTex ("Source", 2D) = "black" {}
    }

    SubShader
    {
        Cull Off
        ZWrite Off
        ZTest Always
        Blend Off

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"

            sampler2D _MainTex;

            // x: output width, y: output height (luma rows), z: 1 when sampling the source gives linear values that
            // must be encoded back to sRGB, w: 1 when the source's v = 0 row is the top of the picture.
            float4 _Params;

            // xy: from output pixel coordinates to source uv (1 / source size to crop, 1 / output size to scale).
            float4 _SourceScale;

            float3 Encoded(float2 pixel)
            {
                float2 uv = pixel * _SourceScale.xy;
                uv.y = _Params.w > 0.5 ? uv.y : 1.0 - uv.y;
                float3 color = saturate(tex2Dlod(_MainTex, float4(uv, 0.0, 0.0)).rgb);
                if (_Params.z > 0.5)
                {
                    color = float3(LinearToGammaSpaceExact(color.r), LinearToGammaSpaceExact(color.g), LinearToGammaSpaceExact(color.b));
                }

                return saturate(color);
            }

            float Luma(float3 color)
            {
                return dot(color, float3(0.2126, 0.7152, 0.0722));
            }

            float4 frag(v2f_img i) : SV_Target
            {
                float width = _Params.x;
                float height = _Params.y;
                float row = floor(i.uv.y * height * 1.5);
                float column = floor(i.uv.x * width);

                if (row < height)
                {
                    float y = Luma(Encoded(float2(column + 0.5, row + 0.5)));
                    return (16.0 + 219.0 * y) / 255.0;
                }

                float chromaRow = row - height;
                float pair = floor(column * 0.5);
                float2 corner = float2(pair * 2.0 + 1.0, chromaRow * 2.0 + 1.0);
                float3 color = (Encoded(corner + float2(-0.5, -0.5)) + Encoded(corner + float2(0.5, -0.5))
                    + Encoded(corner + float2(-0.5, 0.5)) + Encoded(corner + float2(0.5, 0.5))) * 0.25;
                float luma = Luma(color);
                bool isU = column - pair * 2.0 < 0.5;
                float chroma = isU ? (color.b - luma) / 1.8556 : (color.r - luma) / 1.5748;
                return (128.0 + 224.0 * chroma) / 255.0;
            }
            ENDCG
        }
    }

    Fallback Off
}