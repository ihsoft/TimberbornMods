using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace IgorZ.CodeNav;

sealed class SharedServer(string root) {
  const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
  static readonly string Build = typeof(SharedServer).Module.ModuleVersionId.ToString("N");
  readonly string _name = Endpoint(root);
  long _lastQuery = Stopwatch.GetTimestamp();

  static string Endpoint(string root) {
    var path = OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root;
    var key = Encoding.UTF8.GetBytes($"{Environment.UserName}\0{path}");
    return "CodeNav-" + Convert.ToHexString(SHA256.HashData(key))[..32];
  }

  /// <summary>Only a query can start a worker. Reject a different build instead of mixing protocol versions.</summary>
  public Task<string> QueryAsync(string json, CancellationToken token) => SendAsync($"{Build} {json}", true, token);

  /// <summary>Control messages are separate from serialized queries and unavailable to MCP callers.</summary>
  public Task<string> ControlAsync(bool stop) => SendAsync(stop ? "stop" : "info", false, CancellationToken.None);

  async Task<string> SendAsync(string request, bool start, CancellationToken token) {
    using var pipe = new NamedPipeClientStream(".", _name, PipeDirection.InOut, Options);
    try {
      await pipe.ConnectAsync(150, token);
    } catch (TimeoutException) {
      if (!start) {
        return JsonSerializer.Serialize(new { state = "offline", root });
      }
      StartWorker();
      await pipe.ConnectAsync(10000, token);
    }
    using var reader = new StreamReader(pipe, leaveOpen: true);
    using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
    await writer.WriteLineAsync(request.AsMemory(), token);
    return await reader.ReadLineAsync(token) ?? throw new IOException("CodeNav server closed the connection. Retry.");
  }

  void StartWorker() {
    var assembly = typeof(SharedServer).Assembly.Location;
    var config = Path.ChangeExtension(assembly, "runtimeconfig.json");
    var worker = PrepareWorker(assembly);
    // On Windows a direct child can inherit the caller's stdout pipe even with redirected standard streams.
    // Use a hidden shell launch there so the caller sees EOF as soon as its CLI process exits.
    var windows = OperatingSystem.IsWindows();
    using var process = Process.Start(new ProcessStartInfo("dotnet") {
        ArgumentList = { "exec", "--runtimeconfig", config, worker, "--root", root, "server" },
        WorkingDirectory = root,
        UseShellExecute = windows,
        WindowStyle = ProcessWindowStyle.Hidden,
        CreateNoWindow = true,
        RedirectStandardInput = !windows,
        RedirectStandardOutput = !windows,
        RedirectStandardError = !windows,
    }) ?? throw new IOException("Could not start the CodeNav server.");
  }

  // Windows locks loaded assemblies. Keep the build target writable while the worker uses the same dependencies.
  static string PrepareWorker(string assembly) {
    if (!OperatingSystem.IsWindows()) {
      return assembly;
    }
    var worker = Path.ChangeExtension(assembly, $"worker-{Build}.dll");
    var deps = File.ReadAllText(Path.ChangeExtension(assembly, "deps.json"));
    var manifest = deps.Replace("\"CodeNav.dll\"", $"\"{Path.GetFileName(worker)}\"");
    Publish(Path.ChangeExtension(worker, "deps.json"), Encoding.UTF8.GetBytes(manifest));
    Publish(worker, File.ReadAllBytes(assembly));
    return worker;
  }

  // Concurrent starters must never launch a partially written copy.
  static void Publish(string path, byte[] content) {
    if (!File.Exists(path)) {
      var temp = path + "." + Guid.NewGuid().ToString("N");
      try {
        File.WriteAllBytes(temp, content);
        File.Move(temp, path);
      } catch (IOException) when (File.Exists(path)) {
        // Another client published the same build.
      } finally {
        File.Delete(temp);
      }
    }
    if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(content)) {
      throw new IOException("CodeNav build changed. Restart the client after rebuilding.");
    }
  }

  /// <summary>Keep a listener available while clients queue. Start the idle clock after the last reply.</summary>
  public async Task ListenAsync(Func<string, CancellationToken, Task<string>> execute) {
    var setting = Environment.GetEnvironmentVariable("CODENAV_IDLE_SECONDS");
    var idle = int.TryParse(setting, out var seconds) && seconds is > 0 and <= 86400 ? seconds : 900;
    using var stop = new CancellationTokenSource();
    var clients = new List<Task>();
    // FirstPipeInstance arbitrates simultaneous cold starts before anyone loads MSBuild.
    var listener = Listen(Options | PipeOptions.FirstPipeInstance);
    try {
      while (!stop.IsCancellationRequested) {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        var connected = listener.WaitForConnectionAsync(wait.Token);
        var drained = Task.WhenAll(clients);
        if (await Task.WhenAny(connected, drained) == drained) {
          // Status probes must not keep the workspace alive.
          var remaining = TimeSpan.FromSeconds(idle) - Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastQuery));
          wait.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
        }
        try {
          await connected;
        } catch (OperationCanceledException) when (wait.IsCancellationRequested) {
          break;
        }
        var client = listener;
        listener = Listen(Options);
        clients.RemoveAll(t => t.IsCompleted);
        clients.Add(HandleAsync(client, execute, stop, idle));
      }
    } finally {
      listener.Dispose();
      await Task.WhenAll(clients);
    }
  }

  NamedPipeServerStream Listen(PipeOptions options) {
    return new NamedPipeServerStream(_name, PipeDirection.InOut, -1, PipeTransmissionMode.Byte, options);
  }

  async Task HandleAsync(
      NamedPipeServerStream pipe, Func<string, CancellationToken, Task<string>> execute,
      CancellationTokenSource stop, int idle) {
    using (pipe) {
      try {
        using var reader = new StreamReader(pipe, leaveOpen: true);
        using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        using var read = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var request = await reader.ReadLineAsync(read.Token);
        if (request == null) {
          return;
        }
        string reply;
        if (request is "info" or "stop") {
          using var process = Process.GetCurrentProcess();
          reply = JsonSerializer.Serialize(new {
              state = request == "stop" ? "stopping" : "running", root, serverPid = process.Id, idleSeconds = idle,
              workingSetBytes = process.WorkingSet64, privateBytes = process.PrivateMemorySize64,
          });
          if (request == "stop") {
            stop.Cancel();
          }
        } else if (request.StartsWith(Build + " ", StringComparison.Ordinal)) {
          using var cancelled = new CancellationTokenSource();
          var closed = pipe.ReadAsync(new byte[1], cancelled.Token).AsTask();
          var work = execute(request[(Build.Length + 1)..], cancelled.Token);
          try {
            // A client sends one line per connection. EOF cancels only its own queued or running query.
            await Task.WhenAny(work, closed);
            await cancelled.CancelAsync();
            reply = await work;
          } finally {
            Interlocked.Exchange(ref _lastQuery, Stopwatch.GetTimestamp());
          }
        } else {
          reply = """{"state":"error","error":"CodeNav build mismatch. Run server-stop and restart old clients."}""";
        }
        using var write = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await writer.WriteLineAsync(reply.AsMemory(), write.Token);
      } catch (Exception ex) when (ex is IOException or OperationCanceledException) {
        // A disconnected client cannot receive an error. Other clients still own the shared workspace.
      }
    }
  }
}
