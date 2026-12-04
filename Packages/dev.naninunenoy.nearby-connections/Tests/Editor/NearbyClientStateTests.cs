using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;

namespace NearbyConnections.Tests
{
    // NearbyClient against a backend that checks nothing and reports only what a test sends, like a
    // minimal SDK bridge. Every platform must get these checks and events from NearbyClient alone.
    public sealed class NearbyClientStateTests
    {
        private RawBackend backend;
        private NearbyClient client;
        private readonly List<string> found = new List<string>();
        private readonly List<string> lost = new List<string>();
        private readonly List<string> disconnected = new List<string>();
        private readonly List<string> received = new List<string>();

        [SetUp]
        public void SetUp()
        {
            backend = new RawBackend();
            client = new NearbyClient(backend, () => 0);
            found.Clear();
            lost.Clear();
            disconnected.Clear();
            received.Clear();
            client.EndpointFound += endpoint => found.Add(endpoint.Id);
            client.EndpointLost += lost.Add;
            client.Disconnected += disconnected.Add;
            client.BytesReceived += (endpoint, _) => received.Add(endpoint);
        }

        [TearDown]
        public void TearDown() => client.ShutdownAsync();

        [Test]
        public void SecondStartIsRejectedWithoutReachingTheBackend()
        {
            client.StartAdvertisingAsync("Host");
            client.StartDiscoveryAsync();

            AssertFaulted(client.StartAdvertisingAsync("Host"), NearbyError.InvalidState);
            AssertFaulted(client.StartDiscoveryAsync(), NearbyError.InvalidState);
            Assert.That(backend.Commands, Is.EqualTo(new[] { NearbyCommand.StartAdvertising, NearbyCommand.StartDiscovery }));
        }

        [Test]
        public void FailedStartCanBeRetried()
        {
            client.StartAdvertisingAsync("Host");
            backend.Complete(NearbyError.NativeFailure);
            client.Update();

            client.StartAdvertisingAsync("Host");
            Assert.That(backend.Commands.Count(command => command == NearbyCommand.StartAdvertising), Is.EqualTo(2));
        }

        [Test]
        public void StoppingDiscoveryReportsFoundEndpointsAsLost()
        {
            StartDiscovery("A", "B");

            client.StopDiscoveryAsync();
            backend.Complete();
            client.Update();

            Assert.That(lost, Is.EquivalentTo(new[] { "A", "B" }));
        }

        [Test]
        public void LostFromTheBackendIsNotRepeatedWhenDiscoveryStops()
        {
            StartDiscovery("A");
            client.StopDiscoveryAsync();
            backend.Push(new NearbyMessage { Kind = NearbyMessageKind.Lost, Endpoint = "A" });
            backend.Complete();
            client.Update();

            Assert.That(lost, Is.EqualTo(new[] { "A" }));
        }

        [Test]
        public void RepeatedOrLateFoundIsDropped()
        {
            StartDiscovery("A", "A");
            client.StopDiscoveryAsync();
            backend.Push(new NearbyMessage { Kind = NearbyMessageKind.Found, Endpoint = "B" });
            client.Update();

            Assert.That(found, Is.EqualTo(new[] { "A" }));
        }

        [Test]
        public void ConnectionChecksUseTheSessionState()
        {
            AssertFaulted(client.RequestConnectionAsync("A", "Me"), NearbyError.EndpointNotFound);
            AssertFaulted(client.DisconnectAsync("A"), NearbyError.EndpointNotFound);
            AssertFaulted(client.AcceptConnectionAsync(1), NearbyError.InvalidState);

            StartDiscovery("A");
            client.RequestConnectionAsync("A", "Me");
            AssertFaulted(client.RequestConnectionAsync("A", "Me"), NearbyError.InvalidState);
            Assert.That(client.DisconnectAsync("A").IsFaulted, Is.False);
            Assert.That(backend.Commands.Count(command => command == NearbyCommand.RequestConnection), Is.EqualTo(1));
        }

        [Test]
        public void RequestCanBeAnsweredOnce()
        {
            StartDiscovery("A");
            Initiate("A", 5);

            client.AcceptConnectionAsync(5);

            AssertFaulted(client.RejectConnectionAsync(5), NearbyError.InvalidState);
            Assert.That(backend.Commands.Count(command => command == NearbyCommand.RejectConnection), Is.Zero);
        }

        [Test]
        public void ResultEndsThePendingRequest()
        {
            StartDiscovery("A");
            Initiate("A", 5);
            backend.Push(new NearbyMessage
            {
                Kind = NearbyMessageKind.Result, Endpoint = "A", Request = 5, Result = (int)NearbyConnectionStatus.Rejected
            });
            client.Update();

            AssertFaulted(client.AcceptConnectionAsync(5), NearbyError.InvalidState);
            AssertFaulted(client.DisconnectAsync("A"), NearbyError.EndpointNotFound);
            Assert.That(client.RequestConnectionAsync("A", "Me").IsFaulted, Is.False);
        }

        [Test]
        public void BytesOnlyComeFromConnectedEndpoints()
        {
            StartDiscovery("A");
            Initiate("A", 5);
            backend.Push(new NearbyMessage { Kind = NearbyMessageKind.Bytes, Endpoint = "A", Bytes = new byte[1] });
            backend.Push(new NearbyMessage { Kind = NearbyMessageKind.Result, Endpoint = "A", Request = 5 });
            backend.Push(new NearbyMessage { Kind = NearbyMessageKind.Bytes, Endpoint = "A", Bytes = new byte[1] });
            backend.Push(new NearbyMessage { Kind = NearbyMessageKind.Disconnected, Endpoint = "A" });
            backend.Push(new NearbyMessage { Kind = NearbyMessageKind.Disconnected, Endpoint = "A" });
            backend.Push(new NearbyMessage { Kind = NearbyMessageKind.Bytes, Endpoint = "A", Bytes = new byte[1] });
            client.Update();

            Assert.That(received, Is.EqualTo(new[] { "A" }));
            Assert.That(disconnected, Is.EqualTo(new[] { "A" }));
        }

        [Test]
        public void BridgeFailureEndsTheSession()
        {
            var start = client.StartAdvertisingAsync("Host");
            NearbyException fault = null;
            client.Faulted += (endpoint, error) => fault = error;
            backend.Push(new NearbyMessage { Kind = NearbyMessageKind.Failed, Text = "broken" });
            client.Update();

            Assert.That(fault.Error, Is.EqualTo(NearbyError.NativeFailure));
            Assert.That(fault.Message, Is.EqualTo("broken"));
            AssertFaulted(start, NearbyError.NativeFailure);
            Assert.That(client.IsClosed, Is.True);
        }

        private void StartDiscovery(params string[] endpoints)
        {
            client.StartDiscoveryAsync();
            backend.Complete();
            foreach (string endpoint in endpoints)
                backend.Push(new NearbyMessage { Kind = NearbyMessageKind.Found, Endpoint = endpoint, Text = endpoint });
            client.Update();
        }

        private void Initiate(string endpoint, long request)
        {
            backend.Push(new NearbyMessage { Kind = NearbyMessageKind.Initiated, Endpoint = endpoint, Request = request, Code = "0000" });
            client.Update();
        }

        private static void AssertFaulted(Task task, NearbyError error)
        {
            Assert.That(task.IsFaulted, Is.True, $"Task status was {task.Status}.");
            Assert.That(((NearbyException)task.Exception.InnerException).Error, Is.EqualTo(error));
        }

        private sealed class RawBackend : INearbyBackend
        {
            private readonly Queue<NearbyMessage> messages = new Queue<NearbyMessage>();
            private int lastOperation;
            public readonly List<NearbyCommand> Commands = new List<NearbyCommand>();

            public int QueuedMessages => messages.Count;

            public void Submit(int operation, NearbyCommand command, string endpoint, string name, long request, byte[] bytes)
            {
                lastOperation = operation;
                Commands.Add(command);
            }

            // Completes the most recent operation.
            public void Complete(NearbyError error = 0) =>
                Push(new NearbyMessage { Kind = NearbyMessageKind.Completed, Operation = lastOperation, Error = (int)error });

            public void Push(NearbyMessage message) => messages.Enqueue(message);

            public bool TryPoll(out NearbyMessage message) => messages.TryDequeue(out message);

            public void Close() => messages.Clear();
        }
    }
}
