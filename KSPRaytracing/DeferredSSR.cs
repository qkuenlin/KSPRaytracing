using UnityEngine;

namespace KSPRaytracing
{
    // Deferred's screen space reflections (its Deferred.ScreenSpaceReflections component on the flight camera) turned off
    // while RT reflections replace the reflection probe's specular there, and back on afterwards. Off between frames:
    // the component adds its command buffers and sets useSSROnCurrentCamera in OnPreRender, removes and clears them in
    // OnPostRender, so a disabled one leaves nothing behind.
    public static class DeferredSSR
    {
        const string ComponentType = "Deferred.ScreenSpaceReflections";
        const string CameraName = "Camera 00";
        const int SearchInterval = 60; // frames between searches while there's none

        static Behaviour component; // Deferred's, on the current flight camera
        static bool turnedOff;      // by us, to turn back on
        static int nextSearch;

        public static bool Off => turnedOff && component != null;

        // Main thread, every frame. rtReflections: the flight camera traced its reflections into the render recently.
        public static void Update(bool rtReflections)
        {
            if (!rtReflections)
            {
                Restore();
                return;
            }

            if (component == null)
            {
                turnedOff = false; // destroyed with its camera (scene change)
                if (Time.frameCount < nextSearch) return;
                nextSearch = Time.frameCount + SearchInterval;
                component = Find();
                if (component == null) return;
            }

            if (component.enabled)
            {
                component.enabled = false;
                if (!turnedOff) Debug.Log("[KSPRaytracing] Deferred's SSR off while RT reflections apply");
                turnedOff = true;
            }
        }

        public static void Restore()
        {
            if (turnedOff && component != null)
            {
                component.enabled = true;
                Debug.Log("[KSPRaytracing] Deferred's SSR back on");
            }
            turnedOff = false;
        }

        static Behaviour Find()
        {
            foreach (Camera camera in Camera.allCameras)
            {
                if (camera.name != CameraName) continue;
                foreach (MonoBehaviour behaviour in camera.GetComponents<MonoBehaviour>())
                    if (behaviour != null && behaviour.GetType().FullName == ComponentType)
                        return behaviour;
            }
            return null;
        }
    }
}
