namespace MappingTheRealm.Navigation.Render;

internal static class OverlayShader
{
    internal const string Source = """
        cbuffer Frame : register(b0)
        {
            float4x4 projection;
            float3 eye;
            float slopeLimit;
            float4x4 inverseProjection;
            float2 viewport;
            float2 depthRatio;
            float tolerance;
            float hideUI;
            float2 maskRatio;
        };

        Texture2D<float> depth : register(t0);
        Texture2D<float4> mask : register(t1);

        struct Input
        {
            float3 vertex : Position;
            float4 x : World0;
            float4 y : World1;
            float4 z : World2;
            float4 tint : Color;
        };

        struct Fragment
        {
            float3 relative : Position;
            float4 color : Color;
            float4 screen : SV_Position;
            float4 marker : TexCoord;
        };

        static const float heartShape = 1;
        static const float sparkleShape = 2;
        static const float starShape = 3;
        static const float pawShape = 4;

        Fragment project(Input item, float bias)
        {
            float4 p = float4(item.vertex, 1);
            float3 world = float3(dot(p, item.x), dot(p, item.y), dot(p, item.z));
            world -= normalize(world - eye) * bias;
            Fragment output;
            output.relative = world - eye;
            output.screen = mul(float4(world, 1), projection);
            output.color = item.tint;
            output.marker = 0;
            return output;
        }

        Fragment vs(Input item) { return project(item, 0); }
        Fragment vsLines(Input item) { return project(item, 0.05); }

        Fragment vsPrimitive(float3 from : Position0, float3 to : Position1, float halfWidth : Width,
            float4 color : Color, float shape : Shape, uint vertexId : SV_VertexID)
        {
            float2 corner = float2(vertexId & 1, vertexId >> 1);
            float2 uv = corner * 2 - 1;
            float2 direction = to.xy - from.xy;
            bool disc = dot(direction, direction) < 0.0001;
            float3 screenPoint = lerp(from, to, corner.x);
            screenPoint.xy += abs(halfWidth) * (disc ? uv : normalize(float2(-direction.y, direction.x)) * uv.y);

            Fragment output;
            output.screen = float4(screenPoint.xy / viewport * float2(2, -2) + float2(-1, 1), screenPoint.z, 1);
            output.color = color;
            output.relative = 0;
            output.marker = float4(disc ? uv : 0, abs(halfWidth), shape);
            return output;
        }

        float3 reconstruct(float2 pixel, float z)
        {
            float2 uv = pixel / viewport;
            float2 clip = float2(uv.x * 2 - 1, 1 - uv.y * 2);
            float4 position = mul(float4(clip, z, 1), inverseProjection);
            return position.xyz / position.w;
        }

        float3 scenePosition(float2 pixel)
        {
            return reconstruct(pixel, depth.Load(int3(pixel * depthRatio, 0)));
        }

        float4 composite(Fragment input, float3 rgb, bool projected)
        {
            float2 pixel = input.screen.xy;
            if (tolerance > 0 && input.screen.z < depth.Load(int3(pixel * depthRatio, 0)))
            {
                float3 center = scenePosition(pixel);
                float3 dx = scenePosition(pixel + float2(1, 0)) - center;
                float3 dy = scenePosition(pixel + float2(0, 1)) - center;
                float3 normal = normalize(cross(dx, dy));
                float3 world = projected ? reconstruct(pixel, input.screen.z) : input.relative + eye;
                if (abs(dot(center - world, normal)) > tolerance)
                    discard;
            }

            float alpha = input.color.a;
            if (hideUI > 0)
            {
                float visible = 1 - mask.Load(int3(pixel * maskRatio, 0)).a;
                alpha *= visible * visible;
            }
            return float4(rgb, alpha);
        }

        float4 psUnlit(Fragment input) : SV_Target
        {
            return composite(input, input.color.rgb, false);
        }

        float4 psPrimitive(Fragment input) : SV_Target
        {
            float2 uv = input.marker.xy;
            if (input.marker.w == heartShape)
            {
                // Mirror a round lobe and continue its tangent down to the tip.
                float2 p = float2(abs(uv.x) - 0.49, uv.y + 0.36);
                float d = (p.y > max(0, p.x) ? (p.x + p.y) * 0.707107 : length(p)) - 0.51;
                input.color.a *= saturate(0.5 - d * input.marker.z);
                clip(input.color.a - 0.001);
            }
            else if (input.marker.w == sparkleShape)
            {
                // Four-point star with concave sides; the gradient is ~0.5 near the tips, hence the 2x.
                float2 p = sqrt(abs(uv));
                float d = p.x + p.y - 1;
                input.color.a *= saturate(0.5 - d * input.marker.z * 2);
                clip(input.color.a - 0.001);
            }
            else if (input.marker.w == starShape)
            {
                static const float2 fold = float2(0.809017, -0.587785);
                float2 p = float2(abs(uv.x), -uv.y);
                p -= 2 * max(dot(fold, p), 0) * fold;
                p -= 2 * max(dot(float2(-fold.x, fold.y), p), 0) * float2(-fold.x, fold.y);
                p = float2(abs(p.x), p.y - 0.95);
                float2 side = 0.5 * float2(-fold.y, fold.x) - float2(0, 1);
                float d = length(p - side * clamp(dot(p, side) / dot(side, side), 0, 0.95)) * sign(p.y * side.x - p.x * side.y);
                input.color.a *= saturate(0.5 - d * input.marker.z);
                clip(input.color.a - 0.001);
            }
            else if (input.marker.w == pawShape)
            {
                float2 p = float2(abs(uv.x), uv.y);
                float pad = length((p - float2(0, 0.36)) * float2(1, 1.15)) - 0.44;
                float toes = min(length(p - float2(0.27, -0.56)) - 0.23, length(p - float2(0.7, -0.12)) - 0.21);
                input.color.a *= saturate(0.5 - min(pad, toes) * input.marker.z);
                clip(input.color.a - 0.001);
            }
            else
                clip(1 - dot(uv, uv));
            return composite(input, input.color.rgb, true);
        }

        float4 ps(Fragment input) : SV_Target
        {
            float3 normal = normalize(cross(ddx(input.relative), ddy(input.relative)));
            float3 tint = 0.216 * (2 + normal.x + normal.z);
            if (-normal.y < slopeLimit)
                tint = lerp(tint, float3(0.45, 0.15, 0), 0.4);
            return composite(input, input.color.rgb * tint, false);
        }
        """;
}
