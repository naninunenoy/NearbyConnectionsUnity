using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;

namespace NearbyConnections.Tests
{
    public sealed class NearbyClientTests
    {
        private const string Service = "dev.naninunenoy.nearby.tests";
        private readonly List<Peer> peers = new List<Peer>();
        private NearbyInMemoryNetwork network;
        private double now;

        [SetUp]
        public void SetUp()
        {
            now = 0;
            network = new NearbyInMemoryNetwork(() => now);
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var peer in peers) peer.Client.ShutdownAsync();
            peers.Clear();
        }

        [Test]
        public void ConnectsAfterBothSidesAcceptMatchingCodes()
        {
            var host = Add("Host");
            var guest = Add("Guest");

            Connect(host, guest);

            var hostRequest = host.Requests.Single();
            var guestRequest = guest.Requests.Single();
            Assert.That(hostRequest.IsIncoming, Is.True);
            Assert.That(guestRequest.IsIncoming, Is.False);
            Assert.That(hostRequest.Endpoint.Name, Is.EqualTo("Guest"));
            Assert.That(guestRequest.Endpoint.Name, Is.EqualTo("Host"));
            Assert.That(hostRequest.AuthenticationCode, Is.EqualTo(guestRequest.AuthenticationCode));
            Assert.That(host.Results.Single().Status, Is.EqualTo(NearbyConnectionStatus.Connected));
            Assert.That(host.Results.Single().RequestId, Is.EqualTo(hostRequest.Id));
            Assert.That(host.Client.GetConnectedEndpointIds(), Is.EqualTo(new[] { Id(guest) }));
            Assert.That(guest.Client.GetConnectedEndpointIds(), Is.EqualTo(new[] { Id(host) }));
        }

        [Test]
        public void SendsCopiedBytesInBothDirections()
        {
            var host = Add("Host");
            var guest = Add("Guest");
            Connect(host, guest);

            var data = new byte[] { 1, 2, 3 };
            var send = guest.Client.SendBytesAsync(Id(host), data);
            data[0] = 9;
            var reply = host.Client.SendBytesAsync(Id(guest), new byte[] { 4 });
            Pump();

            Assert.That(send.Status, Is.EqualTo(TaskStatus.RanToCompletion));
            Assert.That(reply.Status, Is.EqualTo(TaskStatus.RanToCompletion));
            AssertReceived(host, Id(guest), 1, 2, 3);
            AssertReceived(guest, Id(host), 4);
        }

        [Test]
        public void RejectionByEitherSideRejectsBothAndBlocksSending()
        {
            var host = Add("Host");
            var guest = Add("Guest");
            Request(host, guest);

            host.Client.AcceptConnectionAsync(host.Requests.Single().Id);
            guest.Client.RejectConnectionAsync(guest.Requests.Single().Id);
            Pump();

            Assert.That(host.Results.Single().Status, Is.EqualTo(NearbyConnectionStatus.Rejected));
            Assert.That(guest.Results.Single().Status, Is.EqualTo(NearbyConnectionStatus.Rejected));
            Assert.That(host.Client.GetConnectedEndpointIds(), Is.Empty);
            AssertThrows(NearbyError.InvalidState, () => guest.Client.SendBytesAsync(Id(host), new byte[1]));
        }

        [Test]
        public void EachRequestCanBeAnsweredOnlyOnce()
        {
            var host = Add("Host");
            var guest = Add("Guest");
            Request(host, guest);
            long request = host.Requests.Single().Id;

            var first = host.Client.AcceptConnectionAsync(request);
            var second = host.Client.RejectConnectionAsync(request);
            Pump();

            Assert.That(first.Status, Is.EqualTo(TaskStatus.RanToCompletion));
            AssertFaulted(second, NearbyError.InvalidState);
        }

        [Test]
        public void RequestFromEndedSessionCannotAnswerNewSession()
        {
            var host = Add("Host");
            var guest = Add("Guest");
            Request(host, guest);
            long stale = host.Requests.Single().Id;
            host.Client.ShutdownAsync();
            guest.Client.ShutdownAsync();

            var newHost = Add("Host");
            var newGuest = Add("Guest");
            Request(newHost, newGuest);
            var answer = newHost.Client.AcceptConnectionAsync(stale);
            Pump();

            Assert.That(newHost.Requests.Single().Id, Is.Not.EqualTo(stale));
            AssertFaulted(answer, NearbyError.InvalidState);
            Assert.That(newHost.Results, Is.Empty);
        }

        [Test]
        public void ValidatesSendsBeforeReachingTheNetwork()
        {
            var host = Add("Host");
            var guest = Add("Guest");

            AssertThrows(NearbyError.InvalidState, () => guest.Client.SendBytesAsync(Id(host), new byte[1]));
            Connect(host, guest);
            AssertThrows(NearbyError.PayloadTooLarge,
                () => guest.Client.SendBytesAsync(Id(host), new byte[NearbyClient.MaxBytesPayloadSize + 1]));
            Assert.Throws<ArgumentNullException>(() => guest.Client.SendBytesAsync(Id(host), null));
        }

        [Test]
        public void LosingDiscoveryKeepsTheConnection()
        {
            var host = Add("Host");
            var guest = Add("Guest");
            Connect(host, guest);

            host.Client.StopAdvertisingAsync();
            Pump();
            guest.Client.SendBytesAsync(Id(host), new byte[] { 7 });
            Pump();

            Assert.That(guest.Lost, Is.EqualTo(new[] { Id(host) }));
            Assert.That(guest.Client.GetConnectedEndpointIds(), Is.EqualTo(new[] { Id(host) }));
            AssertReceived(host, Id(guest), 7);
        }

        [Test]
        public void DisconnectNotifiesBothSidesAndAllowsReconnect()
        {
            var host = Add("Host");
            var guest = Add("Guest");
            Connect(host, guest);

            var disconnect = guest.Client.DisconnectAsync(Id(host));
            Pump();

            Assert.That(disconnect.Status, Is.EqualTo(TaskStatus.RanToCompletion));
            Assert.That(guest.Disconnected, Is.EqualTo(new[] { Id(host) }));
            Assert.That(host.Disconnected, Is.EqualTo(new[] { Id(guest) }));
            Assert.That(host.Client.GetConnectedEndpointIds(), Is.Empty);

            host.Requests.Clear();
            guest.Requests.Clear();
            guest.Client.RequestConnectionAsync(Id(host), "Guest");
            Pump();
            Accept(host, guest);

            Assert.That(host.Results.Last().Status, Is.EqualTo(NearbyConnectionStatus.Connected));
            Assert.That(guest.Client.GetConnectedEndpointIds(), Is.EqualTo(new[] { Id(host) }));
        }

        [Test]
        public void StarHostKeepsOtherGuestWhenOneLeaves()
        {
            var host = Add("Host", NearbyStrategy.Star);
            var first = Add("First", NearbyStrategy.Star);
            var second = Add("Second", NearbyStrategy.Star);
            Connect(host, first);
            Connect(host, second);
            Assert.That(host.Client.GetConnectedEndpointIds(), Is.EquivalentTo(new[] { Id(first), Id(second) }));

            network.BreakConnection(host.Client, first.Client);
            Pump();
            second.Client.SendBytesAsync(Id(host), new byte[] { 2 });
            host.Client.SendBytesAsync(Id(second), new byte[] { 3 });
            Pump();

            Assert.That(host.Disconnected, Is.EqualTo(new[] { Id(first) }));
            Assert.That(first.Disconnected, Is.EqualTo(new[] { Id(host) }));
            AssertReceived(host, Id(second), 2);
            AssertReceived(second, Id(host), 3);
        }

        [Test]
        public void PointToPointAllowsOneConnection()
        {
            var host = Add("Host");
            var first = Add("First");
            var second = Add("Second");
            Connect(host, first);

            second.Client.StartDiscoveryAsync();
            Pump();
            var request = second.Client.RequestConnectionAsync(Id(host), "Second");
            Pump();

            Assert.That(request.Status, Is.EqualTo(TaskStatus.RanToCompletion));
            Assert.That(second.Results.Single().Status, Is.EqualTo(NearbyConnectionStatus.Failed));
            Assert.That(host.Requests.Count, Is.EqualTo(1));
        }

        [Test]
        public void ShutdownCancelsPendingOperationsAndNotifiesPeers()
        {
            var host = Add("Host");
            var guest = Add("Guest");
            Connect(host, guest);
            network.HoldOperations = true;
            var held = guest.Client.SendBytesAsync(Id(host), new byte[1]);
            network.HoldOperations = false;

            guest.Client.ShutdownAsync();
            Pump();

            Assert.That(held.IsCanceled, Is.True);
            Assert.That(host.Disconnected, Is.EqualTo(new[] { Id(guest) }));
            Assert.That(guest.Disconnected, Is.Empty);
            AssertThrows(NearbyError.InvalidState, () => guest.Client.StartDiscoveryAsync());
            AssertThrows(NearbyError.InvalidState, () => guest.Client.SendBytesAsync(Id(host), new byte[1]));
        }

        [Test]
        public void ClientCanBeCreatedAgainAfterShutdown()
        {
            var host = Add("Host");
            var guest = Add("Guest");
            Connect(host, guest);
            guest.Client.ShutdownAsync();
            Pump();

            var again = Add("Guest again");
            Connect(host, again);

            Assert.That(host.Client.GetConnectedEndpointIds(), Is.EqualTo(new[] { Id(again) }));
        }

        [Test]
        public void PendingOperationTimeoutEndsTheSession()
        {
            var client = Add("Host");
            network.HoldOperations = true;
            var start = client.Client.StartAdvertisingAsync("Host");

            now = NearbyClient.OperationTimeoutSeconds - 0.1;
            Pump();
            Assert.That(start.IsCompleted, Is.False);

            now = NearbyClient.OperationTimeoutSeconds;
            Pump();
            AssertFaulted(start, NearbyError.Timeout);
            Assert.That(client.Faults.Single().Item1, Is.Null);
            Assert.That(client.Faults.Single().Item2.Error, Is.EqualTo(NearbyError.Timeout));
            Assert.That(client.Client.IsClosed, Is.True);
        }

        [Test]
        public void TooManyPendingOperationsAreRejected()
        {
            var client = Add("Host");
            network.HoldOperations = true;
            for (int i = 0; i < 64; i++) client.Client.StopDiscoveryAsync();

            AssertThrows(NearbyError.InvalidState, () => client.Client.StopDiscoveryAsync());
        }

        [Test]
        public void MissingPermissionsFailStartOperations()
        {
            var client = Add("Host");
            network.DenyPermissions = true;

            var advertise = client.Client.StartAdvertisingAsync("Host");
            var discover = client.Client.StartDiscoveryAsync();
            var stop = client.Client.StopDiscoveryAsync();
            Pump();

            AssertFaulted(advertise, NearbyError.PermissionDenied);
            AssertFaulted(discover, NearbyError.PermissionDenied);
            Assert.That(stop.Status, Is.EqualTo(TaskStatus.RanToCompletion));
            Assert.That(client.Client.IsClosed, Is.False);
        }

        [Test]
        public void FullPayloadQueueEndsOnlyThatConnection()
        {
            var host = Add("Host", NearbyStrategy.Star);
            var first = Add("First", NearbyStrategy.Star);
            var second = Add("Second", NearbyStrategy.Star);
            Connect(host, first);
            Connect(host, second);
            network.MaxQueuedPayloads = 2;

            for (int i = 0; i < 3; i++) first.Client.SendBytesAsync(Id(host), new[] { (byte)i });
            Pump();

            Assert.That(host.Faults.Single().Item1, Is.EqualTo(Id(first)));
            Assert.That(host.Faults.Single().Item2.Error, Is.EqualTo(NearbyError.QueueOverflow));
            Assert.That(first.Disconnected, Is.EqualTo(new[] { Id(host) }));
            Assert.That(host.Client.GetConnectedEndpointIds(), Is.EqualTo(new[] { Id(second) }));
            Assert.That(host.Client.IsClosed, Is.False);
        }

        [Test]
        public void FullMessageQueueEndsTheSession()
        {
            var host = Add("Host");
            var guest = Add("Guest");
            Connect(host, guest);
            network.MaxQueuedMessages = 4;

            // Only the guest updates, so the host's queue fills up.
            for (int i = 0; i < 5; i++)
            {
                guest.Client.SendBytesAsync(Id(host), new byte[1]);
                guest.Client.Update();
            }
            Pump();

            Assert.That(host.Faults.Single().Item1, Is.Null);
            Assert.That(host.Faults.Single().Item2.Error, Is.EqualTo(NearbyError.QueueOverflow));
            Assert.That(host.Client.IsClosed, Is.True);
            Assert.That(guest.Disconnected, Is.EqualTo(new[] { Id(host) }));
        }

        [Test]
        public void LatencyDelaysDeliveryAndRecordsQueueDepth()
        {
            var host = Add("Host");
            var guest = Add("Guest");
            Connect(host, guest);
            network.Latency = 0.05;

            for (int i = 0; i < 3; i++) guest.Client.SendBytesAsync(Id(host), new byte[1]);
            Pump();
            Assert.That(host.Received, Is.Empty);

            now += 0.05;
            host.Client.ResetPeakReceiveQueueDepth();
            Pump();
            Assert.That(host.Received.Count, Is.EqualTo(3));
            Assert.That(host.Client.PeakReceiveQueueDepth, Is.EqualTo(3));
        }

        [Test]
        public void HandlerExceptionsDoNotStopDelivery()
        {
            var host = Add("Host");
            var guest = Add("Guest");
            Connect(host, guest);
            host.Client.BytesReceived += (_, _) => throw new InvalidOperationException("handler");

            UnityEngine.TestTools.LogAssert.Expect(UnityEngine.LogType.Exception,
                new System.Text.RegularExpressions.Regex("handler"));
            guest.Client.SendBytesAsync(Id(host), new byte[] { 5 });
            Pump();

            AssertReceived(host, Id(guest), 5);
        }

        private Peer Add(string name, NearbyStrategy strategy = NearbyStrategy.PointToPoint)
        {
            var client = NearbyClient.Create(new NearbyOptions { ServiceId = Service, Strategy = strategy }, network);
            var peer = new Peer(client, name, network.GetEndpointId(client));
            peers.Add(peer);
            return peer;
        }

        // Captured at creation: a closed client leaves the network.
        private static string Id(Peer peer) => peer.EndpointId;

        private void Pump()
        {
            for (int i = 0; i < 8; i++) network.Update();
        }

        private void Request(Peer host, Peer guest)
        {
            if (!host.Advertising)
            {
                host.Client.StartAdvertisingAsync(host.Name);
                host.Advertising = true;
            }
            guest.Client.StartDiscoveryAsync();
            Pump();
            Assert.That(guest.Found.Select(endpoint => endpoint.Name), Contains.Item(host.Name));
            guest.Client.RequestConnectionAsync(Id(host), guest.Name);
            Pump();
        }

        private void Accept(Peer host, Peer guest)
        {
            host.Client.AcceptConnectionAsync(host.Requests.Last().Id);
            guest.Client.AcceptConnectionAsync(guest.Requests.Last().Id);
            Pump();
        }

        private void Connect(Peer host, Peer guest)
        {
            Request(host, guest);
            Accept(host, guest);
        }

        private static void AssertReceived(Peer peer, string from, params byte[] bytes)
        {
            Assert.That(peer.Received.Count, Is.EqualTo(1));
            Assert.That(peer.Received[0].endpoint, Is.EqualTo(from));
            Assert.That(peer.Received[0].bytes, Is.EqualTo(bytes));
        }

        private static void AssertThrows(NearbyError error, TestDelegate action) =>
            Assert.That(Assert.Throws<NearbyException>(action).Error, Is.EqualTo(error));

        private static void AssertFaulted(Task task, NearbyError error)
        {
            Assert.That(task.IsFaulted, Is.True, $"Task status was {task.Status}.");
            Assert.That(((NearbyException)task.Exception.InnerException).Error, Is.EqualTo(error));
        }

        private sealed class Peer
        {
            public readonly NearbyClient Client;
            public readonly string Name;
            public readonly string EndpointId;
            public bool Advertising;
            public readonly List<NearbyEndpoint> Found = new List<NearbyEndpoint>();
            public readonly List<string> Lost = new List<string>();
            public readonly List<NearbyConnectionRequest> Requests = new List<NearbyConnectionRequest>();
            public readonly List<NearbyConnectionResult> Results = new List<NearbyConnectionResult>();
            public readonly List<string> Disconnected = new List<string>();
            public readonly List<(string endpoint, byte[] bytes)> Received = new List<(string, byte[])>();
            public readonly List<(string, NearbyException)> Faults = new List<(string, NearbyException)>();

            public Peer(NearbyClient client, string name, string endpointId)
            {
                Client = client;
                Name = name;
                EndpointId = endpointId;
                client.EndpointFound += Found.Add;
                client.EndpointLost += Lost.Add;
                client.ConnectionInitiated += Requests.Add;
                client.ConnectionResult += Results.Add;
                client.Disconnected += Disconnected.Add;
                client.BytesReceived += (endpoint, bytes) => Received.Add((endpoint, bytes));
                client.Faulted += (endpoint, error) => Faults.Add((endpoint, error));
            }
        }
    }
}
