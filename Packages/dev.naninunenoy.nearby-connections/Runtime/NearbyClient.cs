using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace NearbyConnections
{
    public sealed class NearbyClient
    {
        // Nearby Connections Android ConnectionsClient.MAX_BYTES_DATA_SIZE.
        public const int MaxBytesPayloadSize = 1047552;
        private const int MaxPendingOperations = 64;
        private const int MaxMessagesPerUpdate = 64;
        internal const double OperationTimeoutSeconds = 30;

        public event Action<NearbyEndpoint> EndpointFound;
        public event Action<string> EndpointLost;
        public event Action<NearbyConnectionRequest> ConnectionInitiated;
        public event Action<NearbyConnectionResult> ConnectionResult;
        public event Action<string> Disconnected;
        public event Action<string, byte[]> BytesReceived;
        public event Action<string, NearbyException> Faulted;

        private static int mainThread;
        private static NearbyClient active;
        // Session state kept in C# so every backend gets the same checks and events.
        private readonly HashSet<string> connected = new HashSet<string>();
        private readonly HashSet<string> discovered = new HashSet<string>();
        private readonly HashSet<string> requesting = new HashSet<string>(); // requested, not yet initiated
        private readonly HashSet<string> initiated = new HashSet<string>(); // initiated, no result yet
        private readonly Dictionary<long, string> unanswered = new Dictionary<long, string>();
        private bool advertising;
        private bool discovering;
        private readonly Dictionary<int, PendingOperation> pending = new Dictionary<int, PendingOperation>();
        private readonly INearbyBackend backend;
        private readonly Func<double> clock;
        private NearbyPump pump;
        private int nextOperation;
        private bool closed;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Initialize()
        {
            mainThread = Thread.CurrentThread.ManagedThreadId;
            active?.Close();
        }

#if UNITY_EDITOR
        // Edit mode tests use the in-memory network without entering play mode.
        [UnityEditor.InitializeOnLoadMethod]
        private static void InitializeEditor() => mainThread = Thread.CurrentThread.ManagedThreadId;
#endif

        internal NearbyClient(INearbyBackend backend, Func<double> clock)
        {
            this.backend = backend;
            this.clock = clock;
        }

        /// <summary>The largest number of native messages waiting at the start of an update since the last reset.</summary>
        public int PeakReceiveQueueDepth { get; private set; }

        public void ResetPeakReceiveQueueDepth()
        {
            CheckMainThread();
            PeakReceiveQueueDepth = 0;
        }

        public static NearbyClient Create(NearbyOptions options)
        {
            CheckMainThread();
            Validate(options);
#if (UNITY_ANDROID || UNITY_IOS) && !UNITY_EDITOR
            if (active != null)
                throw new NearbyException(NearbyError.InvalidState, "A Nearby client is already active.");

#if UNITY_ANDROID
            var client = new NearbyClient(new NearbyAndroidBackend(options), RealTime);
#else
            var client = new NearbyClient(new NearbyIosBackend(options), RealTime);
#endif
            active = client;
            client.StartPump();
            return client;
#else
            throw Unsupported();
#endif
        }

        /// <summary>
        /// Creates a client on an in-memory network instead of the device radio. Clients on the same network
        /// discover and connect to each other in one process, for the Editor and automated tests. Any number of
        /// in-memory clients can be active. In play mode they update every frame; in edit mode call
        /// <see cref="NearbyInMemoryNetwork.Update"/>.
        /// </summary>
        public static NearbyClient Create(NearbyOptions options, NearbyInMemoryNetwork network)
        {
            CheckMainThread();
            Validate(options);
            if (network == null) throw new ArgumentNullException(nameof(network));
            var node = network.AddNode(options);
            var client = new NearbyClient(node, network.Now);
            node.Owner = client;
            client.StartPump();
            return client;
        }

        public static string[] GetMissingAndroidPermissions()
        {
            CheckMainThread();
#if UNITY_ANDROID && !UNITY_EDITOR
            return NearbyAndroidBackend.MissingPermissions();
#else
            throw Unsupported();
#endif
        }

        public string[] GetConnectedEndpointIds()
        {
            CheckMainThread();
            var endpoints = new string[connected.Count];
            connected.CopyTo(endpoints);
            return endpoints;
        }

        // State checks below return a faulted task, as a native rejection does, so callers handle
        // both the same way. Argument errors and a closed session throw.

        public Task StartAdvertisingAsync(string name)
        {
            RequireText(name, nameof(name));
            EnsureOpen();
            if (advertising) return Rejected(NearbyError.InvalidState, "Advertising is already active.");
            advertising = true;
            return Submit(NearbyCommand.StartAdvertising, name: name, done: ok => { if (!ok) advertising = false; });
        }

        public Task StopAdvertisingAsync()
        {
            EnsureOpen();
            advertising = false;
            return Submit(NearbyCommand.StopAdvertising);
        }

        public Task StartDiscoveryAsync()
        {
            EnsureOpen();
            if (discovering) return Rejected(NearbyError.InvalidState, "Discovery is already active.");
            discovering = true;
            return Submit(NearbyCommand.StartDiscovery, done: ok => { if (!ok) discovering = false; });
        }

        public Task StopDiscoveryAsync()
        {
            EnsureOpen();
            discovering = false;
            // Report every found endpoint as lost when discovery stops; not every SDK does.
            var lost = new string[discovered.Count];
            discovered.CopyTo(lost);
            discovered.Clear();
            return Submit(NearbyCommand.StopDiscovery, done: _ =>
            {
                foreach (string endpoint in lost)
                    if (!closed && !discovered.Contains(endpoint)) Notify(EndpointLost, endpoint);
            });
        }

        public Task RequestConnectionAsync(string endpointId, string localName)
        {
            RequireText(endpointId, nameof(endpointId));
            RequireText(localName, nameof(localName));
            EnsureOpen();
            if (HasConnection(endpointId))
                return Rejected(NearbyError.InvalidState, "Connection already pending or established.");
            if (!discovered.Contains(endpointId))
                return Rejected(NearbyError.EndpointNotFound, "Endpoint is not discovered.");
            requesting.Add(endpointId);
            return Submit(NearbyCommand.RequestConnection, endpointId, localName,
                done: ok => { if (!ok) requesting.Remove(endpointId); });
        }

        public Task AcceptConnectionAsync(long requestId) => Answer(NearbyCommand.AcceptConnection, requestId);

        public Task RejectConnectionAsync(long requestId) => Answer(NearbyCommand.RejectConnection, requestId);

        private Task Answer(NearbyCommand command, long requestId)
        {
            EnsureOpen();
            if (!unanswered.Remove(requestId))
                return Rejected(NearbyError.InvalidState, "Connection request is no longer pending.");
            return Submit(command, requestId: requestId);
        }

        public Task SendBytesAsync(string endpointId, byte[] bytes)
        {
            CheckMainThread();
            RequireText(endpointId, nameof(endpointId));
            if (bytes == null) throw new ArgumentNullException(nameof(bytes));
            if (bytes.Length > MaxBytesPayloadSize)
                throw new NearbyException(NearbyError.PayloadTooLarge, "Byte payload is too large.");
            EnsureOpen();
            if (!connected.Contains(endpointId))
                throw new NearbyException(NearbyError.InvalidState, "Endpoint is not connected.");
            return Submit(NearbyCommand.SendBytes, endpointId, bytes: (byte[])bytes.Clone());
        }

        public Task DisconnectAsync(string endpointId)
        {
            RequireText(endpointId, nameof(endpointId));
            EnsureOpen();
            if (!HasConnection(endpointId))
                return Rejected(NearbyError.EndpointNotFound, "Endpoint has no connection.");
            return Submit(NearbyCommand.Disconnect, endpointId);
        }

        public Task ShutdownAsync()
        {
            CheckMainThread();
            Close();
            return Task.CompletedTask;
        }

        private static double RealTime() => Time.realtimeSinceStartupAsDouble;

        private bool HasConnection(string endpoint) =>
            connected.Contains(endpoint) || requesting.Contains(endpoint) || initiated.Contains(endpoint);

        private void EnsureOpen()
        {
            CheckMainThread();
            if (closed)
                throw new NearbyException(NearbyError.InvalidState, "The Nearby session has ended.");
        }

        private static Task Rejected(NearbyError error, string message) =>
            Task.FromException(new NearbyException(error, message));

        private void Forget(string endpoint)
        {
            requesting.Remove(endpoint);
            initiated.Remove(endpoint);
            var stale = new List<long>();
            foreach (var request in unanswered)
                if (request.Value == endpoint) stale.Add(request.Key);
            foreach (long request in stale) unanswered.Remove(request);
        }

        private static void Validate(NearbyOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            RequireText(options.ServiceId, nameof(options.ServiceId));
            if (!Enum.IsDefined(typeof(NearbyStrategy), options.Strategy))
                throw new ArgumentOutOfRangeException(nameof(options.Strategy));
        }

        private void StartPump()
        {
            if (!Application.isPlaying) return;
            var host = new GameObject("Nearby Connections");
            UnityEngine.Object.DontDestroyOnLoad(host);
            pump = host.AddComponent<NearbyPump>();
            pump.Client = this;
        }

        private Task Submit(NearbyCommand command, string endpoint = "", string name = "", long requestId = 0,
            byte[] bytes = null, Action<bool> done = null)
        {
            EnsureOpen();
            if (pending.Count >= MaxPendingOperations)
            {
                done?.Invoke(false);
                throw new NearbyException(NearbyError.InvalidState, "Too many pending Nearby operations.");
            }

            var operation = new PendingOperation(clock() + OperationTimeoutSeconds, done);
            int id = ++nextOperation;
            pending.Add(id, operation);
            try
            {
                backend.Submit(id, command, endpoint, name, requestId, bytes);
            }
            catch (Exception)
            {
                pending.Remove(id);
                done?.Invoke(false);
                throw;
            }
            return operation.Completion.Task;
        }

        internal bool IsClosed => closed;

        internal void Close()
        {
            if (closed) return;
            closed = true;
            connected.Clear();
            discovered.Clear();
            requesting.Clear();
            initiated.Clear();
            unanswered.Clear();
            if (active == this) active = null;
            EndpointFound = null;
            EndpointLost = null;
            ConnectionInitiated = null;
            ConnectionResult = null;
            Disconnected = null;
            BytesReceived = null;
            Faulted = null;
            foreach (PendingOperation operation in pending.Values)
                operation.Completion.TrySetCanceled();
            pending.Clear();
            try
            {
                backend.Close();
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
            if (pump != null)
            {
                pump.Client = null;
                UnityEngine.Object.Destroy(pump.gameObject);
                pump = null;
            }
        }

        internal void Update()
        {
            if (closed) return;
            try
            {
                int depth = backend.QueuedMessages;
                if (depth > PeakReceiveQueueDepth) PeakReceiveQueueDepth = depth;
                for (int count = 0; count < MaxMessagesPerUpdate && !closed; count++)
                {
                    if (!backend.TryPoll(out NearbyMessage message)) break;
                    Dispatch(message);
                }
            }
            catch (Exception exception)
            {
                if (!closed) FailSession(new NearbyException(NearbyError.NativeFailure, exception.Message));
                return;
            }

            if (closed) return;
            double now = clock();
            foreach (var operation in pending.Values)
            {
                if (now < operation.Deadline) continue;
                FailSession(new NearbyException(NearbyError.Timeout, "A Nearby operation timed out."));
                break;
            }
        }

        private void Dispatch(in NearbyMessage message)
        {
            string endpoint = message.Endpoint;
            switch (message.Kind)
            {
                case NearbyMessageKind.Completed:
                    CompleteOperation(message);
                    break;
                case NearbyMessageKind.Found:
                    // Late results from a stopped discovery and repeats are dropped.
                    if (discovering && discovered.Add(endpoint))
                        Notify(EndpointFound, new NearbyEndpoint(endpoint, message.Text));
                    break;
                case NearbyMessageKind.Lost:
                    if (discovered.Remove(endpoint)) Notify(EndpointLost, endpoint);
                    break;
                case NearbyMessageKind.Initiated:
                    requesting.Remove(endpoint);
                    initiated.Add(endpoint);
                    unanswered[message.Request] = endpoint;
                    var request = new NearbyConnectionRequest(message.Request,
                        new NearbyEndpoint(endpoint, message.Text), message.Code, message.Incoming);
                    Notify(ConnectionInitiated, request);
                    break;
                case NearbyMessageKind.Result:
                    Forget(endpoint);
                    var status = (NearbyConnectionStatus)message.Result;
                    if (status == NearbyConnectionStatus.Connected)
                        connected.Add(endpoint);
                    Notify(ConnectionResult, new NearbyConnectionResult(endpoint, message.Request, status, message.NativeCode));
                    break;
                case NearbyMessageKind.Disconnected:
                    Forget(endpoint);
                    if (connected.Remove(endpoint)) Notify(Disconnected, endpoint);
                    break;
                case NearbyMessageKind.Bytes:
                    // Only approved, connected endpoints deliver data.
                    if (connected.Contains(endpoint))
                        Notify(BytesReceived, endpoint, message.Bytes ?? Array.Empty<byte>());
                    break;
                case NearbyMessageKind.Overflow:
                    var overflow = new NearbyException(NearbyError.QueueOverflow, "The Nearby receive queue overflowed.");
                    if (endpoint == null) FailSession(overflow);
                    else
                    {
                        Forget(endpoint);
                        connected.Remove(endpoint);
                        Notify(Faulted, endpoint, overflow);
                    }
                    break;
                case NearbyMessageKind.Failed:
                    FailSession(new NearbyException(NearbyError.NativeFailure, message.Text ?? "The native bridge failed."));
                    break;
            }
        }

        private void CompleteOperation(in NearbyMessage message)
        {
            if (!pending.Remove(message.Operation, out PendingOperation operation)) return;
            operation.Done?.Invoke(message.Error == 0);
            if (message.Error == 0)
            {
                operation.Completion.TrySetResult(true);
                return;
            }

            operation.Completion.TrySetException(new NearbyException((NearbyError)message.Error,
                message.Text, message.NativeCode == 0 ? (int?)null : message.NativeCode));
        }

        private void FailSession(NearbyException exception)
        {
            var handlers = Faulted;
            foreach (var operation in pending.Values)
                operation.Completion.TrySetException(exception);
            pending.Clear();
            Close();
            Notify(handlers, null, exception);
        }

        private static void Notify<T>(Action<T> handlers, T value)
        {
            if (handlers == null) return;
            foreach (Action<T> handler in handlers.GetInvocationList())
            {
                try { handler(value); }
                catch (Exception exception) { Debug.LogException(exception); }
            }
        }

        private static void Notify<T1, T2>(Action<T1, T2> handlers, T1 first, T2 second)
        {
            if (handlers == null) return;
            foreach (Action<T1, T2> handler in handlers.GetInvocationList())
            {
                try { handler(first, second); }
                catch (Exception exception) { Debug.LogException(exception); }
            }
        }

        private static void CheckMainThread()
        {
            if (Thread.CurrentThread.ManagedThreadId != mainThread)
                throw new InvalidOperationException("Use Nearby Connections on the Unity main thread.");
        }

        private static string RequireText(string value, string parameter)
        {
            if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("A non-empty value is required.", parameter);
            return value;
        }

        private static NearbyException Unsupported() =>
            new NearbyException(NearbyError.UnsupportedPlatform,
                "Nearby Connections requires an Android or iOS Player. Use NearbyInMemoryNetwork in the Editor.");

        private sealed class PendingOperation
        {
            public readonly TaskCompletionSource<bool> Completion =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public readonly double Deadline;
            // Runs once with the native result. Not called when the session ends.
            public readonly Action<bool> Done;

            public PendingOperation(double deadline, Action<bool> done)
            {
                Deadline = deadline;
                Done = done;
            }
        }
    }
}
