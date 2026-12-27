using System.Collections.Generic;
using UnityEngine;

namespace KSPRaytracing
{
    // The point and spot lights lighting the RTGI's hits (IndirectRays.hlsl SampleLights): vessel spotlights, cockpit and
    // cabin lights, lamps. Every frame the nearest ones to the camera (at most 128, within MaxDistance of their range) go
    // to the plugin in world space: the IVA's lights are in internal space and are placed with their interior, as the
    // traced interiors are (NativeScene.InternalToWorld). The light list itself is refreshed once a second.
    // Before them KSP's reentry light (AerodynamicsFX.fxLight, orange, as bright as the sun): the only directional light
    // besides the sun, on the active vessel only (its culling mask leaves the terrain out).
    public static class GILights
    {
        public static bool Enabled = true;
        public static int Count { get; private set; }

        const int Max = 128; // Plugin.cpp MaxGILights
        const int Floats = 12; // keep in sync with KSPRT_SetGILights
        const float MaxDistance = 1000f; // beyond the light's range, from the camera
        const float BakedOnlyPenalty = 1e5f; // sorted after every light Unity renders
        const int RefreshFrames = 60;
        const int InternalLayer = 16, InternalLayer2 = 20;

        const float VesselMargin = 10f; // around the vessel's outermost part (their size isn't counted)

        static Light[] lights = new Light[0];
        static AerodynamicsFX aeroFX;
        static float vesselRadius;
        static int refreshFrame = -RefreshFrames, updateFrame = -1;
        static readonly Dictionary<Light, InternalModel> interiors = new Dictionary<Light, InternalModel>();
        static readonly Dictionary<Light, int> owners = new Dictionary<Light, int>(); // NativeScene.OwnerIdOf
        static readonly List<KeyValuePair<float, int>> candidates = new List<KeyValuePair<float, int>>();
        static readonly List<Vector3> positions = new List<Vector3>(), directions = new List<Vector3>();
        static readonly List<Light> passed = new List<Light>();
        static readonly float[] data = new float[Max * Floats];
        // Diagnostics: a light is logged again when its settings change (KSP's lights fade in and out), the lights left
        // out by type once
        static readonly Dictionary<Light, string> logged = new Dictionary<Light, string>();
        static readonly HashSet<Light> loggedSkipped = new HashSet<Light>();
        static int logLines;
        const int MaxLogLines = 500;

        // Once per frame, before the GI rays. cameraWorld: the camera in world space. sun: traced on its own, left out.
        public static void Update(Vector3 cameraWorld, Light sun)
        {
            if (updateFrame == Time.frameCount) return;
            updateFrame = Time.frameCount;

            if (!Enabled)
            {
                if (Count != 0) NativePlugin.SetGILights(data, 0);
                Count = 0;
                return;
            }

            if (Time.frameCount - refreshFrame >= RefreshFrames)
            {
                refreshFrame = Time.frameCount;
                lights = Object.FindObjectsOfType<Light>();
                interiors.Clear();
                owners.Clear();
                if (aeroFX == null && HighLogic.LoadedSceneIsFlight) aeroFX = Object.FindObjectOfType<AerodynamicsFX>();
                vesselRadius = VesselRadius();
                foreach (Light light in lights)
                    if (light != null && light != sun && (aeroFX == null || light != aeroFX.fxLight) && light.isActiveAndEnabled && light.type != LightType.Point && light.type != LightType.Spot &&
                        logLines < MaxLogLines && loggedSkipped.Add(light))
                    {
                        logLines++;
                        Debug.Log($"[KSPRaytracing] GI light left out: {light.name} (parent {(light.transform.parent != null ? light.transform.parent.name : "none")}), " +
                                  $"{light.type}, intensity {light.intensity:F2}, color {light.color}, culling mask 0x{light.cullingMask:X}, layer {light.gameObject.layer}");
                    }
            }

            candidates.Clear();
            positions.Clear();
            directions.Clear();
            passed.Clear();
            foreach (Light light in lights)
            {
                if (light == null || light == sun || !light.isActiveAndEnabled || light.intensity <= 0f ||
                    (light.type != LightType.Point && light.type != LightType.Spot))
                    continue;

                Transform t = light.transform;
                Vector3 position = t.position, direction = t.forward;
                int layer = light.gameObject.layer;
                if (!interiors.TryGetValue(light, out InternalModel model))
                {
                    model = light.GetComponentInParent<InternalModel>();
                    interiors[light] = model;
                }
                if (model != null || layer == InternalLayer || layer == InternalLayer2)
                {
                    if (InternalSpace.Instance == null) continue;
                    Matrix4x4 toWorld = NativeScene.InternalToWorld(model);
                    position = toWorld.MultiplyPoint3x4(position);
                    direction = toWorld.MultiplyVector(direction);
                }

                float distance = Vector3.Distance(position, cameraWorld) - light.range;
                if (distance > MaxDistance) continue;

                // The lights Unity renders first, the baked only ones (the editors' lightmap baking rigs: dozens, dim, in
                // the lightmap) after them: the realtime ones (the VAB's floodlights) aren't crowded out of the 128
                LightBakingOutput baking = light.bakingOutput;
                bool bakedOnly = baking.isBaked && baking.lightmapBakeType == LightmapBakeType.Baked;
                candidates.Add(new KeyValuePair<float, int>(distance + (bakedOnly ? BakedOnlyPenalty : 0f), positions.Count));
                positions.Add(position);
                directions.Add(direction.normalized);
                passed.Add(light);
            }

            candidates.Sort((a, b) => a.Key.CompareTo(b.Key));
            int lightIndex = AddReentryLight(sun) ? 1 : 0;
            int count = Mathf.Min(candidates.Count + lightIndex, Max);
            for (int i = 0; i < candidates.Count && lightIndex < count; i++)
            {
                int source = candidates[i].Value;
                Light light = passed[source];
                Vector3 position = positions[source], direction = directions[source];
                string settings = $"{light.type}, range {light.range:F1}, intensity {light.intensity:F2}, color {light.color}, " +
                                  (light.type == LightType.Spot ? $"spot {light.spotAngle:F0} deg" : "");
                if (logLines < MaxLogLines && (!logged.TryGetValue(light, out string last) || last != settings))
                {
                    logged[light] = settings;
                    logLines++;
                    Debug.Log($"[KSPRaytracing] GI light: {light.name} (parent {(light.transform.parent != null ? light.transform.parent.name : "none")}, " +
                              $"id {light.GetInstanceID()}), {settings}, " +
                              $"cookie {(light.cookie != null ? light.cookie.name : "default")}, render mode {light.renderMode}, shadows {light.shadows}, culling mask 0x{light.cullingMask:X}, " +
                              $"layer {light.gameObject.layer}, {(interiors.TryGetValue(light, out InternalModel m) && m != null ? "interior " + m.internalName : "world")}, " +
                              $"{Vector3.Distance(position, cameraWorld):F1} m from the camera, baked {light.bakingOutput.lightmapBakeType}{(light.bakingOutput.isBaked ? "" : " (not baked)")}");
                }
                Color color = light.color * light.intensity;
                float halfAngle = light.spotAngle * 0.5f * Mathf.Deg2Rad;
                bool spot = light.type == LightType.Spot;

                int o = lightIndex * Floats;
                data[o + 0] = position.x; data[o + 1] = position.y; data[o + 2] = position.z; data[o + 3] = light.range;
                data[o + 4] = color.r; data[o + 5] = color.g; data[o + 6] = color.b; data[o + 7] = spot ? Mathf.Cos(halfAngle) : -2f;
                data[o + 8] = direction.x; data[o + 9] = direction.y; data[o + 10] = direction.z; if (!owners.TryGetValue(light, out int owner))
                {
                    owner = NativeScene.OwnerIdOf(light);
                    owners[light] = owner;
                }
                data[o + 11] = owner;
                lightIndex++;
            }

            Count = count;
            NativePlugin.SetGILights(data, count);
        }

        // From the vessel's position (its root part) to its outermost part
        static float VesselRadius()
        {
            Vessel vessel = HighLogic.LoadedSceneIsFlight ? FlightGlobals.ActiveVessel : null;
            if (vessel == null) return 0f;
            Vector3 center = vessel.transform.position;
            float square = 0f;
            foreach (Part part in vessel.parts)
                if (part != null) square = Mathf.Max(square, (part.transform.position - center).sqrMagnitude);
            return Mathf.Sqrt(square) + VesselMargin;
        }

        // The reentry light in the first slot, while it's on
        static bool AddReentryLight(Light sun)
        {
            Light light = aeroFX != null ? aeroFX.fxLight : null;
            Vessel vessel = HighLogic.LoadedSceneIsFlight ? FlightGlobals.ActiveVessel : null;
            if (light == null || light == sun || vessel == null || light.type != LightType.Directional || !light.isActiveAndEnabled || light.intensity <= 0f)
                return false;

            if (!reentryLogged)
            {
                reentryLogged = true;
                Debug.Log($"[KSPRaytracing] GI light: {light.name}, the reentry light, intensity {light.intensity:F2}, color {light.color}, " +
                          $"culling mask 0x{light.cullingMask:X}, within {vesselRadius:F1} m of {vessel.vesselName}");
            }
            Vector3 center = vessel.transform.position, direction = light.transform.forward;
            Color color = light.color * light.intensity;
            data[0] = center.x; data[1] = center.y; data[2] = center.z; data[3] = vesselRadius;
            data[4] = color.r; data[5] = color.g; data[6] = color.b; data[7] = -3f; // directional (Lights.hlsli)
            data[8] = direction.x; data[9] = direction.y; data[10] = direction.z; data[11] = 0f;
            return true;
        }

        static bool reentryLogged;
    }
}
