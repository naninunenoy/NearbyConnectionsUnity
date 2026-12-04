#if UNITY_ANDROID && !UNITY_EDITOR
using System;
using UnityEngine;

namespace NearbyConnections
{
    internal sealed class NearbyAndroidBackend : INearbyBackend
    {
        private const string BridgeClass = "com.example.nearbyconnections.NearbyBridge";
        private readonly AndroidJavaObject bridge;

        public NearbyAndroidBackend(NearbyOptions options)
        {
            using var activity = CurrentActivity();
            bridge = new AndroidJavaObject(BridgeClass, activity, options.ServiceId, (int)options.Strategy);
        }

        public static string[] MissingPermissions()
        {
            using var activity = CurrentActivity();
            using var bridgeType = new AndroidJavaClass(BridgeClass);
            return bridgeType.CallStatic<string[]>("missingPermissions", activity);
        }

        public int QueuedMessages => bridge.Call<int>("queued");

        public void Submit(int operation, NearbyCommand command, string endpoint, string name, long request, byte[] bytes)
        {
            // An empty array keeps the JNI signature stable for commands without a payload.
            var signed = Array.Empty<sbyte>();
            if (bytes != null && bytes.Length != 0)
            {
                signed = new sbyte[bytes.Length];
                Buffer.BlockCopy(bytes, 0, signed, 0, bytes.Length);
            }
            bridge.Call("submit", operation, (int)command, endpoint, name, request, signed);
        }

        public bool TryPoll(out NearbyMessage message)
        {
            message = default;
            using var java = bridge.Call<AndroidJavaObject>("poll");
            if (java == null) return false;

            message.Kind = (NearbyMessageKind)java.Get<int>("kind");
            if (message.Kind == NearbyMessageKind.Completed)
            {
                message.Operation = java.Get<int>("operation");
                message.Error = java.Get<int>("error");
                if (message.Error != 0)
                {
                    message.NativeCode = java.Get<int>("nativeCode");
                    message.Text = java.Get<string>("text");
                }
                return true;
            }

            message.Endpoint = java.Get<string>("endpoint");
            switch (message.Kind)
            {
                case NearbyMessageKind.Found:
                    message.Text = java.Get<string>("text");
                    break;
                case NearbyMessageKind.Initiated:
                    message.Request = java.Get<long>("request");
                    message.Text = java.Get<string>("text");
                    message.Code = java.Get<string>("code");
                    message.Incoming = java.Get<bool>("incoming");
                    break;
                case NearbyMessageKind.Result:
                    message.Request = java.Get<long>("request");
                    message.Result = java.Get<int>("result");
                    message.NativeCode = java.Get<int>("nativeCode");
                    break;
                case NearbyMessageKind.Bytes:
                    var signed = java.Get<sbyte[]>("bytes");
                    var bytes = new byte[signed.Length];
                    Buffer.BlockCopy(signed, 0, bytes, 0, bytes.Length);
                    message.Bytes = bytes;
                    break;
            }
            return true;
        }

        public void Close()
        {
            try
            {
                bridge.Call("close");
            }
            finally
            {
                bridge.Dispose();
            }
        }

        private static AndroidJavaObject CurrentActivity()
        {
            using var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
            return player.GetStatic<AndroidJavaObject>("currentActivity");
        }
    }
}
#endif
