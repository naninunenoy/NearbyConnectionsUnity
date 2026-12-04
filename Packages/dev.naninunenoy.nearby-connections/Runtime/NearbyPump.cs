using UnityEngine;

namespace NearbyConnections
{
    internal sealed class NearbyPump : MonoBehaviour
    {
        internal NearbyClient Client;

        private void Update() => Client?.Update();

#if !UNITY_EDITOR
        // The first release ends the session in the background. The Editor keeps in-memory sessions
        // while it loses focus.
        private void OnApplicationPause(bool paused)
        {
            if (paused) Client?.Close();
        }
#endif

        private void OnDestroy() => Client?.Close();
    }
}
