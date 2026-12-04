#if UNITY_IOS && !UNITY_EDITOR
using System;
using System.Runtime.InteropServices;
using UnityEngine;

namespace NearbyConnections
{
    internal sealed class NearbyIosBackend : INearbyBackend
    {
        [DllImport("__Internal")] private static extern void NC_Create(string service, int strategy);
        [DllImport("__Internal")] private static extern void NC_Close();
        [DllImport("__Internal")] private static extern void NC_Submit(int operation, int command, string endpoint, string name, long request, byte[] data, int length);
        [DllImport("__Internal")] private static extern IntPtr NC_Poll();
        [DllImport("__Internal")] private static extern int NC_QueueLength();
        [DllImport("__Internal")] private static extern int NC_CopyPayload(byte[] destination, int length);
        [DllImport("__Internal")] private static extern void NC_Free(IntPtr value);

#pragma warning disable CS0649 // Populated by JsonUtility.
        [Serializable, UnityEngine.Scripting.Preserve]
        private sealed class IosMessage
        {
            public int kind, operation, error, nativeCode, result, length;
            public long request;
            public string endpoint, text, code;
            public bool incoming;
        }
#pragma warning restore CS0649

        public NearbyIosBackend(NearbyOptions options) => NC_Create(options.ServiceId, (int)options.Strategy);

        public int QueuedMessages => NC_QueueLength();

        public void Submit(int operation, NearbyCommand command, string endpoint, string name, long request, byte[] bytes) =>
            NC_Submit(operation, (int)command, endpoint, name, request, bytes, bytes?.Length ?? 0);

        public bool TryPoll(out NearbyMessage message)
        {
            message = default;
            IntPtr pointer = NC_Poll();
            if (pointer == IntPtr.Zero) return false;

            IosMessage native;
            try { native = JsonUtility.FromJson<IosMessage>(Marshal.PtrToStringAnsi(pointer)); }
            finally { NC_Free(pointer); }
            if (native == null) throw new InvalidOperationException("Invalid native message.");

            message = new NearbyMessage
            {
                Kind = (NearbyMessageKind)native.kind,
                Operation = native.operation,
                Error = native.error,
                NativeCode = native.nativeCode,
                Result = native.result,
                Request = native.request,
                // JsonUtility turns a missing string into "", but a session-wide message must have a null endpoint.
                Endpoint = string.IsNullOrEmpty(native.endpoint) ? null : native.endpoint,
                Text = native.text,
                Code = native.code,
                Incoming = native.incoming
            };
            if (message.Kind == NearbyMessageKind.Bytes)
            {
                var data = new byte[native.length];
                if (NC_CopyPayload(data, data.Length) != data.Length)
                    throw new InvalidOperationException("Invalid native payload.");
                message.Bytes = data;
            }
            return true;
        }

        public void Close() => NC_Close();
    }
}
#endif
