// KSP's glow on the parts pointed at or selected, over DLSS Ray Reconstruction's output (RayReconstruction.cpp): the part
// shaders' rim light, which the C# side turned off in the image (PartGlow.cs), computed again from the ray traced view's
// normals: color * (1 - N.V)^falloff, added in gamma space as they do. Per render pixel, interpolated at the output's
// pixels, the image's jitter taken off.

Texture2D<float4> Glow : register(t0);   // the parts' rim color (times its alpha), else black
Texture2D<float4> Input : register(t1);  // world position, w = view depth (0: nothing there)
Texture2D<float4> Guide : register(t2);  // world normal
Texture2D<float> GlowDepth : register(t3);  // the parts' alone, reversed (1 near, 0 far)
Texture2D<float> SceneDepth : register(t4); // the image's: something nearer hides the glow
RWTexture2D<float4> Output : register(u0);

struct Constants
{
    uint width; // the output's
    uint height;
    uint renderWidth;
    uint renderHeight;
    float2 jitter; // render pixels: the image is moved by it
    float falloff;
    uint raw; // the output is before the image effects: beyond white too
    float3 cameraPos;
};

ConstantBuffer<Constants> g_Constants : register(b0);

float3 GlowAt(int2 pixel)
{
    pixel = clamp(pixel, 0, int2(g_Constants.renderWidth, g_Constants.renderHeight) - 1);
    const float3 color = Glow[pixel].rgb;
    if (!any(color > 0.0)) return 0.0;
    // Near / distance: a relative tolerance, a fraction of the distance
    const float depth = GlowDepth[pixel], sceneDepth = SceneDepth[pixel];
    if (abs(depth - sceneDepth) > 0.002 * max(depth, sceneDepth)) return 0.0;
    const float4 input = Input[pixel];
    const float3 normal = Guide[pixel].xyz;
    const float lengthSq = dot(normal, normal);
    if (input.w <= 0.0 || !(lengthSq > 1e-8)) return 0.0;
    const float nDotV = dot(normal * rsqrt(lengthSq), normalize(g_Constants.cameraPos - input.xyz));
    return color * pow(max(1.0 - saturate(nDotV), 1e-5), g_Constants.falloff);
}

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= g_Constants.width || id.y >= g_Constants.height)
        return;
    const float2 renderSize = float2(g_Constants.renderWidth, g_Constants.renderHeight);
    const float2 position = (id.xy + 0.5) / float2(g_Constants.width, g_Constants.height) * renderSize + g_Constants.jitter - 0.5;
    const int2 corner = (int2)floor(position);
    const float2 f = position - corner;
    const float3 glow = lerp(lerp(GlowAt(corner), GlowAt(corner + int2(1, 0)), f.x),
                             lerp(GlowAt(corner + int2(0, 1)), GlowAt(corner + int2(1, 1)), f.x), f.y);
    if (any(glow > 0.0))
    {
        const float3 color = Output[id.xy].rgb + glow;
        Output[id.xy] = float4(g_Constants.raw != 0 ? color : saturate(color), 1.0);
    }
}
