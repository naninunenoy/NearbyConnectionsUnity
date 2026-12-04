using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace NearbyConnections
{
    /// <summary>
    /// A process-local stand-in for the Nearby radio. Clients created with
    /// <see cref="NearbyClient.Create(NearbyOptions, NearbyInMemoryNetwork)"/> on the same network discover, approve,
    /// exchange bytes and disconnect like devices do on Android, so scenes and tests run in the Editor.
    /// It does not model radio range, signal loss timing or platform-specific failures.
    /// </summary>
    public sealed class NearbyInMemoryNetwork
    {
        private const int StatusError = 13; // ConnectionsStatusCodes.STATUS_ERROR
        private const int StatusRejected = 8004; // ConnectionsStatusCodes.STATUS_CONNECTION_REJECTED
        // Unique across networks and sessions, like the native bridges.
        private static long nextRequest;
        private static int nextEndpoint;
        private readonly List<Node> nodes = new List<Node>();

        /// <param name="clock">Seconds on a monotonic clock. Defaults to <c>Time.realtimeSinceStartupAsDouble</c>.</param>
        public NearbyInMemoryNetwork(Func<double> clock = null)
        {
            Now = clock ?? (() => Time.realtimeSinceStartupAsDouble);
        }

        internal Func<double> Now { get; }

        /// <summary>Seconds before a message from one client reaches another.</summary>
        public double Latency { get; set; }

        /// <summary>Fails advertising, discovery and connection requests with <see cref="NearbyError.PermissionDenied"/>.</summary>
        public bool DenyPermissions { get; set; }

        /// <summary>Leaves new operations pending without completing them, to exercise timeouts.</summary>
        public bool HoldOperations { get; set; }

        public int MaxQueuedMessages { get; set; } = 256;
        public int MaxQueuedPayloads { get; set; } = 128;
        public int MaxQueuedBytes { get; set; } = 4 * 1024 * 1024;

        /// <summary>Updates every client on this network. Play mode does this every frame.</summary>
        public void Update()
        {
            foreach (var node in nodes.ToArray())
                node.Owner?.Update();
        }

        /// <summary>The endpoint ID that other clients see for <paramref name="client"/>.</summary>
        public string GetEndpointId(NearbyClient client) => Find(client)?.Id;

        /// <summary>Drops the connection between two clients as if the link failed.</summary>
        public void BreakConnection(NearbyClient first, NearbyClient second)
        {
            var a = Find(first);
            var b = Find(second);
            if (a == null || b == null || !a.Links.TryGetValue(b.Id, out var link)) return;
            EndLink(link, null);
        }

        internal Node AddNode(NearbyOptions options)
        {
            var node = new Node(this, $"M{++nextEndpoint:X3}", options.ServiceId, options.Strategy);
            nodes.Add(node);
            return node;
        }

        private Node Find(NearbyClient client) => client == null ? null : nodes.FirstOrDefault(node => node.Owner == client);

        private Node Find(string id) => nodes.FirstOrDefault(node => node.Id == id);

        private IEnumerable<Node> Peers(Node node) => nodes.Where(other => other != node && !other.Stopped &&
            other.ServiceId == node.ServiceId && other.Strategy == node.Strategy).ToArray();

        private void EndLink(Link link, Node actor)
        {
            link.A.Links.Remove(link.B.Id);
            link.B.Links.Remove(link.A.Id);
            Report(link.A, link.B, link.RequestA);
            Report(link.B, link.A, link.RequestB);

            void Report(Node side, Node other, long request)
            {
                double delay = side == actor ? 0 : Latency;
                if (link.Connected) side.Enqueue(Message(NearbyMessageKind.Disconnected, other.Id), delay);
                else side.Enqueue(Result(other.Id, request, NearbyConnectionStatus.Failed, StatusError), delay);
            }
        }

        private static NearbyMessage Message(NearbyMessageKind kind, string endpoint) =>
            new NearbyMessage { Kind = kind, Endpoint = endpoint };

        private static NearbyMessage Result(string endpoint, long request, NearbyConnectionStatus status, int code) =>
            new NearbyMessage
            {
                Kind = NearbyMessageKind.Result, Endpoint = endpoint, Request = request, Result = (int)status, NativeCode = code
            };

        internal sealed class Link
        {
            public Node A, B;
            public long RequestA, RequestB;
            public bool? AnswerA, AnswerB;
            public bool Connected;
        }

        internal sealed class Node : INearbyBackend
        {
            private readonly NearbyInMemoryNetwork network;
            private readonly List<(double due, NearbyMessage message)> queue = new List<(double, NearbyMessage)>();
            private readonly HashSet<string> discovered = new HashSet<string>();
            private int queuedPayloads;
            private int queuedBytes;
            private string advertisedName;
            private bool discovering;

            public readonly string Id;
            public readonly string ServiceId;
            public readonly NearbyStrategy Strategy;
            public readonly Dictionary<string, Link> Links = new Dictionary<string, Link>();
            public NearbyClient Owner;
            public bool Stopped;

            public Node(NearbyInMemoryNetwork network, string id, string serviceId, NearbyStrategy strategy)
            {
                this.network = network;
                Id = id;
                ServiceId = serviceId;
                Strategy = strategy;
            }

            public int QueuedMessages
            {
                get
                {
                    double now = network.Now();
                    int count = 0;
                    while (count < queue.Count && queue[count].due <= now) count++;
                    return count;
                }
            }

            public bool TryPoll(out NearbyMessage message)
            {
                if (queue.Count == 0 || queue[0].due > network.Now())
                {
                    message = default;
                    return false;
                }
                message = queue[0].message;
                queue.RemoveAt(0);
                if (message.Bytes != null)
                {
                    queuedPayloads--;
                    queuedBytes -= message.Bytes.Length;
                }
                return true;
            }

            public void Close()
            {
                Stop();
                ClearQueue();
                network.nodes.Remove(this);
            }

            public void Submit(int operation, NearbyCommand command, string endpoint, string name, long request, byte[] bytes)
            {
                if (Stopped || network.HoldOperations) return;
                if (network.DenyPermissions && command is NearbyCommand.StartAdvertising or NearbyCommand.StartDiscovery
                        or NearbyCommand.RequestConnection)
                {
                    Complete(operation, NearbyError.PermissionDenied, "Nearby permissions are required");
                    return;
                }

                switch (command)
                {
                    case NearbyCommand.StartAdvertising: StartAdvertising(operation, name); break;
                    case NearbyCommand.StopAdvertising: StopAdvertising(); Complete(operation); break;
                    case NearbyCommand.StartDiscovery: StartDiscovery(operation); break;
                    case NearbyCommand.StopDiscovery: StopDiscovery(); Complete(operation); break;
                    case NearbyCommand.RequestConnection: RequestConnection(operation, endpoint, name); break;
                    case NearbyCommand.AcceptConnection: Respond(operation, request, true); break;
                    case NearbyCommand.RejectConnection: Respond(operation, request, false); break;
                    case NearbyCommand.SendBytes: Send(operation, endpoint, bytes); break;
                    case NearbyCommand.Disconnect: Disconnect(operation, endpoint); break;
                    default: Complete(operation, NearbyError.InvalidState, "Unknown command"); break;
                }
            }

            private void StartAdvertising(int operation, string name)
            {
                if (advertisedName != null)
                {
                    Complete(operation, NearbyError.InvalidState, "Advertising is already active");
                    return;
                }
                advertisedName = name;
                Complete(operation);
                foreach (var peer in network.Peers(this))
                    if (peer.discovering) peer.Found(this);
            }

            private void StopAdvertising()
            {
                if (advertisedName == null) return;
                advertisedName = null;
                foreach (var peer in network.Peers(this)) peer.Lose(Id, network.Latency);
            }

            private void StartDiscovery(int operation)
            {
                if (discovering)
                {
                    Complete(operation, NearbyError.InvalidState, "Discovery is already active");
                    return;
                }
                discovering = true;
                Complete(operation);
                foreach (var peer in network.Peers(this))
                    if (peer.advertisedName != null) Found(peer);
            }

            private void StopDiscovery()
            {
                discovering = false;
                foreach (var id in discovered.ToArray()) Lose(id, 0);
            }

            private void Found(Node advertiser)
            {
                if (!discovered.Add(advertiser.Id)) return;
                var message = Message(NearbyMessageKind.Found, advertiser.Id);
                message.Text = advertiser.advertisedName;
                Enqueue(message, network.Latency);
            }

            private void Lose(string id, double delay)
            {
                if (discovered.Remove(id)) Enqueue(Message(NearbyMessageKind.Lost, id), delay);
            }

            private void RequestConnection(int operation, string endpoint, string name)
            {
                if (Links.ContainsKey(endpoint))
                {
                    Complete(operation, NearbyError.InvalidState, "Connection already pending or established");
                    return;
                }
                if (!discovered.Contains(endpoint))
                {
                    Complete(operation, NearbyError.EndpointNotFound, "Endpoint is no longer discovered");
                    return;
                }
                if (Strategy == NearbyStrategy.PointToPoint && Links.Count != 0)
                {
                    Complete(operation, NearbyError.InvalidState, "Point-to-point allows one connection");
                    return;
                }

                Complete(operation);
                var target = network.Find(endpoint);
                if (target == null || target.Stopped || target.advertisedName == null ||
                    (Strategy == NearbyStrategy.PointToPoint && target.Links.Count != 0))
                {
                    Enqueue(Result(endpoint, 0, NearbyConnectionStatus.Failed, StatusError), network.Latency);
                    return;
                }

                var link = new Link { A = this, B = target, RequestA = ++nextRequest, RequestB = ++nextRequest };
                Links[target.Id] = link;
                target.Links[Id] = link;
                string code = (link.RequestB * 7919 % 10000).ToString("D4");
                Enqueue(Initiated(link.RequestA, target.Id, target.advertisedName, code, false), network.Latency);
                target.Enqueue(Initiated(link.RequestB, Id, name, code, true), network.Latency);
            }

            private static NearbyMessage Initiated(long request, string endpoint, string name, string code, bool incoming)
            {
                var message = Message(NearbyMessageKind.Initiated, endpoint);
                message.Request = request;
                message.Text = name;
                message.Code = code;
                message.Incoming = incoming;
                return message;
            }

            private void Respond(int operation, long request, bool accept)
            {
                var link = Links.Values.FirstOrDefault(candidate => !candidate.Connected &&
                    (candidate.A == this ? candidate.RequestA == request && candidate.AnswerA == null
                        : candidate.RequestB == request && candidate.AnswerB == null));
                if (link == null)
                {
                    Complete(operation, NearbyError.InvalidState, "Connection request is no longer pending");
                    return;
                }

                if (link.A == this) link.AnswerA = accept;
                else link.AnswerB = accept;
                Complete(operation);

                var other = link.A == this ? link.B : link.A;
                if (!accept)
                {
                    Links.Remove(other.Id);
                    other.Links.Remove(Id);
                    Enqueue(Result(other.Id, OwnRequest(link, this), NearbyConnectionStatus.Rejected, StatusRejected), 0);
                    other.Enqueue(Result(Id, OwnRequest(link, other), NearbyConnectionStatus.Rejected, StatusRejected),
                        network.Latency);
                }
                else if (link.AnswerA == true && link.AnswerB == true)
                {
                    link.Connected = true;
                    Enqueue(Result(other.Id, OwnRequest(link, this), NearbyConnectionStatus.Connected, 0), 0);
                    other.Enqueue(Result(Id, OwnRequest(link, other), NearbyConnectionStatus.Connected, 0), network.Latency);
                }
            }

            private static long OwnRequest(Link link, Node side) => link.A == side ? link.RequestA : link.RequestB;

            private void Send(int operation, string endpoint, byte[] bytes)
            {
                if (!Links.TryGetValue(endpoint, out var link) || !link.Connected)
                {
                    Complete(operation, NearbyError.InvalidState, "Endpoint is not connected");
                    return;
                }
                if (bytes.Length > NearbyClient.MaxBytesPayloadSize)
                {
                    Complete(operation, NearbyError.PayloadTooLarge, "Byte payload is too large");
                    return;
                }
                Complete(operation);
                var receiver = link.A == this ? link.B : link.A;
                receiver.Receive(this, link, (byte[])bytes.Clone());
            }

            private void Receive(Node sender, Link link, byte[] bytes)
            {
                var message = Message(NearbyMessageKind.Bytes, sender.Id);
                message.Bytes = bytes;
                if (Enqueue(message, network.Latency) || Stopped) return;
                // The receiver's payload queue is full: end this connection, as the Android bridge does.
                network.EndLink(link, this);
                Enqueue(Message(NearbyMessageKind.Overflow, sender.Id), 0);
            }

            private void Disconnect(int operation, string endpoint)
            {
                if (!Links.TryGetValue(endpoint, out var link))
                {
                    Complete(operation, NearbyError.EndpointNotFound, "Endpoint has no connection");
                    return;
                }
                network.EndLink(link, this);
                Complete(operation);
            }

            private void Complete(int operation, NearbyError error = 0, string text = null) =>
                Enqueue(new NearbyMessage
                {
                    Kind = NearbyMessageKind.Completed, Operation = operation, Error = (int)error, Text = text
                }, 0);

            internal bool Enqueue(NearbyMessage message, double delay)
            {
                if (Stopped) return false;
                if (message.Bytes != null)
                {
                    if (queuedPayloads >= network.MaxQueuedPayloads ||
                        message.Bytes.Length > network.MaxQueuedBytes - queuedBytes) return false;
                    queuedPayloads++;
                    queuedBytes += message.Bytes.Length;
                }
                if (queue.Count < network.MaxQueuedMessages)
                {
                    double due = network.Now() + delay;
                    int index = queue.Count;
                    while (index > 0 && queue[index - 1].due > due) index--;
                    queue.Insert(index, (due, message));
                    return true;
                }

                // Too many messages: the session ends, as it does on the device.
                ClearQueue();
                queue.Add((network.Now(), Message(NearbyMessageKind.Overflow, null)));
                Stop();
                return false;
            }

            private void ClearQueue()
            {
                queue.Clear();
                queuedPayloads = 0;
                queuedBytes = 0;
            }

            private void Stop()
            {
                if (Stopped) return;
                StopAdvertising();
                discovering = false;
                discovered.Clear();
                Stopped = true;
                foreach (var link in Links.Values.ToArray()) network.EndLink(link, this);
            }
        }
    }
}
