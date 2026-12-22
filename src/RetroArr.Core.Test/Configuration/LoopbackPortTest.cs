using System.Net;
using System.Net.Sockets;
using NUnit.Framework;
using RetroArr.Core.Configuration;

namespace RetroArr.Core.Test.Configuration
{
    [TestFixture]
    public class LoopbackPortTest
    {
        [Test]
        public void FirstFree_SkipsATakenPort_AndLeavesTheFreeOneUsable()
        {
            var taken = new TcpListener(IPAddress.Loopback, 0);
            var other = new TcpListener(IPAddress.Loopback, 0);
            taken.Start();
            other.Start();
            var takenPort = ((IPEndPoint)taken.LocalEndpoint).Port;
            var otherPort = ((IPEndPoint)other.LocalEndpoint).Port;
            try
            {
                Assert.That(LoopbackPort.FirstFree(takenPort, otherPort), Is.EqualTo(0), "all taken: the system picks one");

                other.Stop();
                Assert.That(LoopbackPort.FirstFree(takenPort, otherPort), Is.EqualTo(otherPort));
                Assert.That(() => other.Start(), Throws.Nothing, "the probe must not keep the port");
            }
            finally
            {
                taken.Stop();
                other.Stop();
            }
        }
    }
}
