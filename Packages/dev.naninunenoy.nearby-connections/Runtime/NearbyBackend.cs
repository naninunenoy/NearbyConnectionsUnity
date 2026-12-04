using System;

namespace NearbyConnections
{
    // The bridge protocol. These definitions are the source of NearbyProtocol.java and NearbyProtocol.swift:
    // after changing them, run Tools > Nearby Connections > Generate Bridge Protocol. NearbyProtocolTests
    // fails while the generated files are out of date. Keep the values stable.
    internal enum NearbyCommand
    {
        StartAdvertising, StopAdvertising, StartDiscovery, StopDiscovery,
        RequestConnection, AcceptConnection, RejectConnection, SendBytes, Disconnect
    }

    // Each kind lists the NearbyMessage fields it carries, in the order of the generated factory parameters.
    // Fields not listed keep their default value.
    internal enum NearbyMessageKind
    {
        // Error is 0 on success or a NearbyError value.
        [NearbyFields(nameof(NearbyMessage.Operation), nameof(NearbyMessage.Error), nameof(NearbyMessage.NativeCode), nameof(NearbyMessage.Text))]
        Completed,
        [NearbyFields(nameof(NearbyMessage.Endpoint), nameof(NearbyMessage.Text))]
        Found,
        [NearbyFields(nameof(NearbyMessage.Endpoint))]
        Lost,
        [NearbyFields(nameof(NearbyMessage.Endpoint), nameof(NearbyMessage.Request), nameof(NearbyMessage.Text), nameof(NearbyMessage.Code), nameof(NearbyMessage.Incoming))]
        Initiated,
        // Result is a NearbyConnectionStatus value.
        [NearbyFields(nameof(NearbyMessage.Endpoint), nameof(NearbyMessage.Request), nameof(NearbyMessage.Result), nameof(NearbyMessage.NativeCode))]
        Result,
        [NearbyFields(nameof(NearbyMessage.Endpoint))]
        Disconnected,
        [NearbyFields(nameof(NearbyMessage.Endpoint), nameof(NearbyMessage.Bytes))]
        Bytes,
        // A null endpoint ends the whole session; with an endpoint it ends only that connection.
        [NearbyFields(nameof(NearbyMessage.Endpoint))]
        Overflow,
        // The bridge cannot continue; Text says why. Ends the session with NativeFailure.
        [NearbyFields(nameof(NearbyMessage.Text))]
        Failed
    }

    internal struct NearbyMessage
    {
        public NearbyMessageKind Kind;
        public int Operation, Error, NativeCode, Result;
        public long Request;
        // Null, never empty, when a message is not about one endpoint.
        public string Endpoint;
        public string Text, Code;
        public bool Incoming;
        public byte[] Bytes;
    }

    [AttributeUsage(AttributeTargets.Field)]
    internal sealed class NearbyFieldsAttribute : Attribute
    {
        public string[] Fields { get; }

        public NearbyFieldsAttribute(params string[] fields) => Fields = fields;
    }

    // One platform session. NearbyClient owns the C# state and the checks shared by every platform
    // (duplicate start, unknown endpoint, answered request, data from unconnected endpoints, lost
    // endpoints when discovery stops); a backend only moves commands and messages. Every member is
    // called on the Unity main thread. A backend never reports messages from an earlier session:
    // each session gets a new backend instance.
    internal interface INearbyBackend
    {
        void Submit(int operation, NearbyCommand command, string endpoint, string name, long request, byte[] bytes);
        bool TryPoll(out NearbyMessage message);
        int QueuedMessages { get; }
        void Close();
    }
}
