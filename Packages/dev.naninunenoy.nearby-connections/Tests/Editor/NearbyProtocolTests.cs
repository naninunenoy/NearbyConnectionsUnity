using System.IO;
using NearbyConnections.Editor;
using NUnit.Framework;

namespace NearbyConnections.Tests
{
    public sealed class NearbyProtocolTests
    {
        // The committed Java and Swift protocol files must match NearbyBackend.cs and NearbyTypes.cs.
        [Test]
        public void GeneratedBridgeProtocolIsUpToDate()
        {
            string root = NearbyProtocolGenerator.PackageRoot();
            foreach (var file in NearbyProtocolGenerator.Generate())
            {
                string path = Path.Combine(root, file.Key);
                Assert.That(File.Exists(path), Is.True, $"{file.Key} is missing.");
                // Git may check the file out with CRLF line endings.
                string committed = File.ReadAllText(path).Replace("\r\n", "\n");
                Assert.That(committed, Is.EqualTo(file.Value),
                    $"{file.Key} is out of date. Run Tools > Nearby Connections > Generate Bridge Protocol.");
            }
        }
    }
}
