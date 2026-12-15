using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Threading;
using System.Collections.Generic;

namespace Slugchat
{
    internal sealed class Bridge : IDisposable
    {
        private static readonly int gamePid = ReadGamePid();
        private readonly TcpListener listener;
        private readonly Func<long, Command, Reply> dispatch;
        private readonly Action<long> disconnect;
        private readonly Control[] roles;
        private readonly Dictionary<long, int> clientSlots = new Dictionary<long, int>();
        private readonly Func<bool> traceRoutes;
        private readonly HashSet<TcpClient> clients = new HashSet<TcpClient>();
        private volatile bool stopped;
        private long serial;
        internal int Port { get { return ((IPEndPoint)listener.LocalEndpoint).Port; } }

        private static int ReadGamePid()
        {
            using (var process = System.Diagnostics.Process.GetCurrentProcess()) return process.Id;
        }

        internal Bridge(Control control, int port, Func<long, Command, Reply> dispatch = null,
            Action<long> disconnect = null)
        {
            this.dispatch = dispatch ?? control.Request;
            this.disconnect = disconnect ?? control.Disconnect;
            traceRoutes = () => control.TraceRoutes;
            listener = Listen(port);
        }

        internal Bridge(Func<int, Control> roles, int port, bool traceRoutes = false)
        {
            this.roles = new Control[5];
            for (int slot = 1; slot <= 4; slot++)
            {
                this.roles[slot] = roles(slot);
                this.roles[slot].UseMenuRoleRouting();
            }
            this.traceRoutes = () => traceRoutes;
            dispatch = Dispatch;
            disconnect = DisconnectRole;
            listener = Listen(port);
        }

        private TcpListener Listen(int port)
        {
            var tcp = new TcpListener(IPAddress.Loopback, port);
            tcp.Start(16);
            new Thread(() => Accept(tcp)) { IsBackground = true, Name = "Slugchat listener" }.Start();
            return tcp;
        }

        internal Reply Dispatch(long client, Command request)
        {
            if (request == null) return new Reply { error = "invalid_request" };
            int bound;
            lock (clientSlots) clientSlots.TryGetValue(client, out bound);
            if (request.op == "menu_actor_bind")
            {
                if (bound != 0 && bound != request.slot) return new Reply { error = "actor_binding_locked" };
                if (request.slot < 1 || request.slot > 4) return new Reply { error = "actor_binding_required" };
                var reply = roles[request.slot].BindMenuRole(client, request);
                if (reply.ok)
                    lock (clientSlots) clientSlots[client] = request.slot;
                return reply;
            }
            if (bound != 0) return roles[bound].Request(client, request);
            switch (request.op)
            {
                case "menu_agent_register":
                case "menu_agent_status":
                case "menu_agent_unregister":
                    var result = MenuAgentRegistry.Request(request);
                    result.menuSoloRoute = MenuAgentRegistry.ActiveMode == "story" && roles[1].HasSoloMenuRoute;
                    return result;
                case "debug_leave":
                    return new Reply { ok = true };
                case "runtime_handshake":
                    return new Reply { ok = true };
                default:
                    return new Reply { error = "actor_binding_required" };
            }
        }

        private void DisconnectRole(long client)
        {
            int slot;
            lock (clientSlots)
            {
                if (!clientSlots.TryGetValue(client, out slot)) return;
                clientSlots.Remove(client);
            }
            roles[slot].Disconnect(client);
        }

        private void Accept(TcpListener tcp)
        {
            while (!stopped)
            {
                TcpClient socket;
                try { socket = tcp.AcceptTcpClient(); }
                catch (SocketException) { if (stopped) return; throw; }
                catch (ObjectDisposedException) { return; }
                lock (clients)
                {
                    if (stopped || clients.Count >= 16) { socket.Close(); continue; }
                    clients.Add(socket);
                }
                ThreadPool.QueueUserWorkItem(delegate { Serve(socket); });
            }
        }

        private void Serve(TcpClient socket)
        {
            long client = Interlocked.Increment(ref serial);
            try
            {
                socket.NoDelay = true;
                socket.SendTimeout = 3000;
                using (NetworkStream stream = socket.GetStream())
                    ServeLines(dispatch, client, stream, stream, traceRoutes());
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            catch (SocketException) { }
            finally
            {
                disconnect(client);
                lock (clients) { clients.Remove(socket); }
                socket.Close();
            }
        }

        internal static void ServeLines(Func<long, Command, Reply> dispatch, long client, Stream input, Stream output, bool traceRoutes)
        {
            using (var line = new MemoryStream())
            {
                var reader = new DataContractJsonSerializer(typeof(Command));
                var writer = new DataContractJsonSerializer(typeof(Reply));
                int lineLimit = traceRoutes ? 16384 : 1024;
                int maximumLine = Math.Max(lineLimit, ActorActionScript.MaxWireBytes);
                int b;
                while ((b = input.ReadByte()) != -1)
                {
                    if (b != 10)
                    {
                        if (line.Length >= maximumLine) break;
                        line.WriteByte((byte)b);
                        continue;
                    }
                    line.Position = 0;
                    Reply reply;
                    try
                    {
                        var request = (Command)reader.ReadObject(line);
                        int requestLimit = request != null && request.op == "action_script_start" ?
                            ActorActionScript.MaxWireBytes : lineLimit;
                        if (line.Length > requestLimit) break;
                        reply = dispatch(client, request);
                        if (request != null && request.gameProcess && reply.ok) reply.gamePid = gamePid;
                    }
                    catch (SerializationException) { reply = new Reply { error = "invalid_json" }; }
                    line.SetLength(0);
                    writer.WriteObject(line, reply);
                    line.WriteByte(10);
                    line.WriteTo(output);
                    output.Flush();
                    line.SetLength(0);
                }
            }
        }

        public void Dispose()
        {
            stopped = true;
            listener.Stop();
            lock (clients) { foreach (var client in clients) client.Close(); }
        }
    }
}
