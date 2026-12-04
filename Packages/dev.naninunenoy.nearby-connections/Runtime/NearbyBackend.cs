namespace NearbyConnections
{
    // Command and message codes are shared with the Android and iOS bridges. Keep the values stable.
    internal enum NearbyCommand
    {
        StartAdvertising, StopAdvertising, StartDiscovery, StopDiscovery,
        RequestConnection, AcceptConnection, RejectConnection, SendBytes, Disconnect
    }

    internal enum NearbyMessageKind
    {
        Completed, Found, Lost, Initiated, Result, Disconnected, Bytes, Overflow
    }

    internal struct NearbyMessage
    {
        public NearbyMessageKind Kind;
        public int Operation, Error, NativeCode, Result;
        public long Request;
        // Null, never empty, when a message is not about one endpoint. An Overflow with a null
        // endpoint ends the whole session; with an endpoint it ends only that connection.
        public string Endpoint;
        public string Text, Code;
        public bool Incoming;
        public byte[] Bytes;
    }

    // One platform session. NearbyClient owns the C# state; a backend only moves commands and
    // messages. Every member is called on the Unity main thread. A backend never reports
    // messages from an earlier session: each session gets a new backend instance.
    internal interface INearbyBackend
    {
        void Submit(int operation, NearbyCommand command, string endpoint, string name, long request, byte[] bytes);
        bool TryPoll(out NearbyMessage message);
        int QueuedMessages { get; }
        void Close();
    }
}
