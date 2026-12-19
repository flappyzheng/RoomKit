using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Fantasy.Generated;
using NetSync;
using RoomKit;
using RoomKit.Fantasy.Client;

namespace RoomKit.Demo.Client
{
    /// <summary>与 Demo.Server 的 DemoNetBehaviour 保持同一份字段/方法集合（线格式由名称与类型决定）。</summary>
    public sealed class DemoNetBehaviour
    {
        [SyncVar] public int Counter;

        [SyncVar] public string LastCommand = string.Empty;

        [Command]
        public void CmdHello(string text)
        {
            LastCommand = text;
        }
    }

    public static class Program
    {
        private static readonly string TicketFile = Path.Combine(Path.GetTempPath(), "roomkit-demo-ticket.txt");

        public static async Task<int> Main(string[] args)
        {
            var exitCode = 1;

            global::Fantasy.Client.Run(async () =>
            {
                // RoomKit.Fantasy.Client 程序集里的协议注册（C2R_JoinRoomRequest / R2C_RoomFrame 等）
                await new RoomKit_Fantasy_Client_AssemblyInitializer().Initialize();

                // 等 Game 场景把票据写出来
                var ticket = string.Empty;
                for (var i = 0; i < 100 && string.IsNullOrEmpty(ticket); i++)
                {
                    try
                    {
                        if (File.Exists(TicketFile)) ticket = File.ReadAllText(TicketFile).Trim();
                    }
                    catch (Exception)
                    {
                        // ignore and retry
                    }

                    if (string.IsNullOrEmpty(ticket)) await Task.Delay(100);
                }

                if (string.IsNullOrEmpty(ticket))
                {
                    Console.WriteLine("[Demo.Client] 没有读到票据文件（检查服务端是否已启动）");
                    return;
                }

                FantasyRoomClient? client = null;
                Exception? lastError = null;
                for (var attempt = 0; attempt < 30 && client == null; attempt++)
                {
                    try
                    {
                        client = await FantasyRoomClient.ConnectAsync("127.0.0.1", 39201, RoomProtocol.Tcp, ticket);
                    }
                    catch (Exception e)
                    {
                        lastError = e;
                        await Task.Delay(200);
                    }
                }

                if (client == null)
                {
                    Console.WriteLine("[Demo.Client] 连接 Room Scene 失败: " + lastError?.Message);
                    return;
                }

                using (client)
                {
                    var behaviour = new DemoNetBehaviour();
                    client.RegisterSceneObject(1, behaviour);

                    var closedReason = -1;
                    client.RoomClosed += reason => closedReason = reason;

                    var sw = Stopwatch.StartNew();
                    var last = 0.0;
                    var commandSent = false;
                    var sawCounter = false;
                    var commandEchoed = false;

                    while (sw.Elapsed.TotalSeconds < 10)
                    {
                        var now = sw.Elapsed.TotalSeconds;
                        client.Tick(now - last);
                        last = now;

                        if (behaviour.Counter >= 2) sawCounter = true;

                        if (!commandSent && sawCounter && client.World.IsClientReady)
                        {
                            client.World.SendCommand(behaviour, nameof(DemoNetBehaviour.CmdHello), "hello-room");
                            commandSent = true;
                        }

                        if (commandSent && behaviour.LastCommand == "hello-room")
                        {
                            commandEchoed = true;
                        }

                        if (commandEchoed && closedReason >= 0)
                        {
                            Console.WriteLine($"[Demo.Client] OK counter={behaviour.Counter} lastCommand={behaviour.LastCommand} closedReason={closedReason}");
                            exitCode = 0;
                            break;
                        }

                        await Task.Delay(10);
                    }

                    if (exitCode != 0)
                    {
                        Console.WriteLine($"[Demo.Client] 超时 counter={behaviour.Counter} lastCommand={behaviour.LastCommand} closed={closedReason} ready={client.World.IsClientReady}");
                    }
                }
            });

            return exitCode;
        }
    }
}
