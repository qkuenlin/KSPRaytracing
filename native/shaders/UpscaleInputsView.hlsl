// The upscale's inputs on the screen (InputsView.cpp), one or all of them in a grid, in place of the upscaled image: exactly
// the textures the upscaler was given. The grid's cells, from the top left (the C# side's Upscaling.InputView, which labels
// them): without a ray reconstruction color, depth, motion; with one also its guides, 3 x 3.

Texture2D<float4> Color : register(t0);           // gamma space, linear with FlagGuides
Texture2D<float> Depth : register(t1);            // Unity's reversed depth, the view depth with FlagGuides
Texture2D<float2> Motion : register(t2);          // UV, current minus previous
Texture2D<float4> DiffuseAlbedo : register(t3);   // linear
Texture2D<float4> SpecularAlbedo : register(t4);  // linear
Texture2D<float4> NormalRoughness : register(t5);
Texture2D<float> HitDistance : register(t6);
Texture2D<float4> BeforeLayers : register(t7);    // linear, black when not given
RWTexture2D<float4> Output : register(u0);

struct Constants
{
    uint width; // the output's
    uint height;
    uint renderWidth;
    uint renderHeight;
    uint view;
    uint flags;
    float cameraNear;
    float cameraFar;
};

ConstantBuffer<Constants> g_Constants : register(b0);

static const uint FlagGuides = 1;

// Upscaling.InputView
static const uint ViewAll = 1;
static const uint ViewColor = 2;
static const uint ViewDepth = 3;
static const uint ViewMotion = 4;
static const uint ViewDiffuseAlbedo = 5;
static const uint ViewSpecularAlbedo = 6;
static const uint ViewNormals = 7;
static const uint ViewRoughness = 8;
static const uint ViewHitDistance = 9;
static const uint ViewBeforeLayers = 10;

float3 ToGamma(float3 color) { return pow(saturate(color), 1.0 / 2.2); }

// A distance from black (near) through blue, purple and pink to white (far), logarithmic
float3 Distance(float value, float near, float far)
{
    const float x = saturate(log2(max(value, near) / near) / log2(far / near)) * 4.0;
    const float3 ramp[5] = { float3(0.0, 0.0, 0.0), float3(0.05, 0.1, 0.8), float3(0.5, 0.1, 0.8), float3(1.0, 0.5, 0.75), float3(1.0, 1.0, 1.0) };
    const uint i = min((uint)x, 3u);
    return lerp(ramp[i], ramp[i + 1], x - i);
}

float3 Show(uint view, uint2 pixel)
{
    const bool guides = (g_Constants.flags & FlagGuides) != 0;
    const float n = g_Constants.cameraNear, f = g_Constants.cameraFar;
    float3 value = 0.0;
    if (view == ViewColor)
    {
        value = Color[pixel].rgb;
        if (all(isfinite(value)) && guides) value = ToGamma(value);
    }
    else if (view == ViewDepth)
    {
        float depth = Depth[pixel];
        if (!guides) depth = n * f / (n + saturate(depth) * (f - n));
        value = isfinite(depth) ? Distance(depth, n, f) : depth;
    }
    else if (view == ViewMotion)
    {
        // Grey: still; red and green: along x and y, half way to the end at 4 pixels
        const float2 motion = Motion[pixel] * float2(g_Constants.renderWidth, g_Constants.renderHeight);
        value = float3(0.5 + 0.5 * motion / (abs(motion) + 4.0), 0.5);
    }
    else if (view == ViewDiffuseAlbedo) value = ToGamma(DiffuseAlbedo[pixel].rgb);
    else if (view == ViewSpecularAlbedo) value = ToGamma(SpecularAlbedo[pixel].rgb);
    else if (view == ViewNormals)
    {
        const float3 normal = NormalRoughness[pixel].xyz;
        value = any(normal != 0.0) ? normal * 0.5 + 0.5 : 0.0; // black: none (the sky)
    }
    else if (view == ViewBeforeLayers) value = ToGamma(BeforeLayers[pixel].rgb);
    else if (view == ViewRoughness) value = NormalRoughness[pixel].w;
    else if (view == ViewHitDistance)
    {
        const float distance = HitDistance[pixel];
        value = distance <= 0.0 ? 0.0 : Distance(distance, 0.05, 10000.0);
    }
    // Not a number: magenta
    return all(isfinite(value)) ? saturate(value) : float3(1.0, 0.0, 1.0);
}

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= g_Constants.width || id.y >= g_Constants.height)
        return;
    float2 uv = (id.xy + 0.5) / float2(g_Constants.width, g_Constants.height);
    uint view = g_Constants.view;
    if (view == ViewAll)
    {
        // The rows from the top: the image's first row is the screen's bottom one
        const uint cells = (g_Constants.flags & FlagGuides) != 0 ? 3 : 2;
        const float2 scaled = uv * cells;
        const uint2 cell = min((uint2)scaled, cells - 1);
        view = ViewColor + (cells - 1 - cell.y) * cells + cell.x;
        uv = scaled - cell;
        const float2 border = 1.5 * cells / float2(g_Constants.width, g_Constants.height);
        if (any(uv < border) || any(uv > 1.0 - border) || view > (cells == 3 ? ViewBeforeLayers : ViewMotion))
        {
            Output[id.xy] = float4(0.0, 0.0, 0.0, 1.0);
            return;
        }
    }
    const uint2 renderSize = uint2(g_Constants.renderWidth, g_Constants.renderHeight);
    Output[id.xy] = float4(Show(view, min((uint2)(uv * renderSize), renderSize - 1)), 1.0);
}
