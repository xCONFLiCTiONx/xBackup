using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace xBackup
{
    /// <summary>
    /// Lightweight single-instance Named Pipe IPC so secondary launches
    /// restore the running tray instance or trigger scheduled runs cleanly.
    /// </summary>
    public static class SingleInstancePipe
    {
        public const string PipeName = "xBackup_IPC_Pipe_v1";

        public static bool TrySendCommand(string command, int timeoutMs = 2000)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
                client.Connect(timeoutMs);
                using var writer = new StreamWriter(client, Encoding.UTF8, leaveOpen: false) { AutoFlush = true };
                writer.WriteLine(command);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static void StartServer(Action<string> onCommand, CancellationToken ct)
        {
            _ = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        using var server = new NamedPipeServerStream(
                            PipeName,
                            PipeDirection.In,
                            1,
                            PipeTransmissionMode.Byte,
                            PipeOptions.Asynchronous);

                        await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                        using var reader = new StreamReader(server, Encoding.UTF8);
                        string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(line))
                        {
                            onCommand(line.Trim());
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("IPC", $"Pipe server error: {ex.Message}");
                        try { await Task.Delay(500, ct).ConfigureAwait(false); } catch { break; }
                    }
                }
            }, ct);
        }
    }
}
