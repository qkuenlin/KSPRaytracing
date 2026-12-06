using System.Diagnostics;

namespace KSPRaytracing
{
    // RTGI's main thread costs and work, summed since the debug window's stats last read them (KSPRaytracingAddon)
    public static class GIStats
    {
        public static double SkyMs, EnvironmentMs, LightsMs; // sky capture (part of the environment), environment, lights
        public static long Pixels;                           // GI pixels traced (one ray each, every view)
        public static long ReflectionPixels;                 // RT reflection pixels traced
        public static int Views;                             // GI views traced

        public static double Elapsed(long startTicks) => (Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency;

        public static void Reset()
        {
            SkyMs = EnvironmentMs = LightsMs = 0;
            Pixels = ReflectionPixels = 0;
            Views = 0;
        }
    }
}
