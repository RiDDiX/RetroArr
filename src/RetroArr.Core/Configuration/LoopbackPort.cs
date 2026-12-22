using System.Net;
using System.Net.Sockets;

namespace RetroArr.Core.Configuration
{
    public static class LoopbackPort
    {
        // The first of these ports nothing listens on, else 0 (the system picks one).
        // Kestrel's Listen() only registers the endpoint, so a taken port shows only once the app starts.
        public static int FirstFree(params int[] ports)
        {
            foreach (var port in ports)
            {
                var probe = new TcpListener(IPAddress.Loopback, port);
                try
                {
                    probe.Start();
                    return port;
                }
                catch (SocketException) { }
                finally { probe.Stop(); }
            }
            return 0;
        }
    }
}
