using System.Collections.Concurrent;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JellyCloud;

public sealed class CloudstreamEngine : IDisposable
{
    private readonly string data;
    private readonly ILogger<CloudstreamEngine> logger;
    private readonly IDisposable stopping;
    private readonly SemaphoreSlim gate = new(1);
    private EngineProcess? current;

    public CloudstreamEngine(IApplicationPaths paths, IHostApplicationLifetime lifetime, ILogger<CloudstreamEngine> logger)
    {
        data = Path.Combine(paths.DataPath, "jellycloud-engine");
        this.logger = logger;
        stopping = lifetime.ApplicationStopping.Register(() => current?.Dispose());
    }

    internal string Packages => Path.Combine(data, "packages");

    internal async Task<EngineProcess> StartAsync(string settingsKey, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (current is { Alive: true } engine && engine.SettingsKey == settingsKey) return engine;
            current?.Dispose();
            Directory.CreateDirectory(data);
            var assets = Path.Combine(Path.GetDirectoryName(typeof(Plugin).Assembly.Location)!, "cloudstream");
            var java = FindJava(assets);
            var args = new ProcessStartInfo(java)
            {
                WorkingDirectory = data, CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            args.Environment.Clear();
            if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("SystemRoot") is { } systemRoot)
                args.Environment["SystemRoot"] = systemRoot;
            foreach (var arg in new[]
            {
                "-Xms32m", "-Xmx384m", "-XX:ActiveProcessorCount=2", "-Djava.awt.headless=true",
                "-Dfile.encoding=UTF-8", "-Duser.home=" + data, "-Djava.io.tmpdir=" + data,
                "-cp", Path.Combine(assets, "engine", "*"), "dev.akash.cs3engine.jvm.MainKt", "--stdio", data
            }) args.ArgumentList.Add(arg);

            current = new EngineProcess(Process.Start(args) ?? throw new InvalidOperationException("Cloudstream engine did not start."), settingsKey);
            try
            {
                var hello = await current.CallAsync("hello", new { }, TimeSpan.FromSeconds(8), ct);
                logger.LogInformation("JellyCloud started Cloudstream engine {Version}.", CloudstreamJson.Text(hello, "engine"));
                return current;
            }
            catch
            {
                current.Dispose();
                current = null;
                throw;
            }
        }
        finally { gate.Release(); }
    }

    public object Status()
    {
        var engine = current;
        if (engine is not { Alive: true }) return new { running = false, loaded = 0, rssMiB = 0L };
        return new { running = true, loaded = engine.Extensions.Values.Count(job => job.IsValueCreated && job.Value.IsCompletedSuccessfully), rssMiB = engine.RssMiB };
    }

    private string FindJava(string assets)
    {
        if (!OperatingSystem.IsLinux())
            throw new NotSupportedException("The bundled Cloudstream engine targets Linux x64 and arm64.");
        var architecture = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => throw new NotSupportedException("The bundled Cloudstream engine does not support this CPU.")
        };
        var installed = Path.Combine(data, "temurin-17.0.21.1-" + architecture);
        var binary = Path.Combine(installed, "bin", "java");
        if (File.Exists(binary)) return binary;

        var archive = Path.Combine(assets, $"jre-{architecture}.tar.gz");
        var scratch = installed + "-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(scratch);
        try
        {
            using var file = File.OpenRead(archive);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            TarFile.ExtractToDirectory(gzip, scratch, overwriteFiles: false);
            Directory.Move(Directory.GetDirectories(scratch).Single(), installed);
            if (!File.Exists(binary)) throw new InvalidDataException("Bundled Java executable is missing.");
            return binary;
        }
        finally { Directory.Delete(scratch, recursive: true); }
    }

    public void Dispose()
    {
        stopping.Dispose();
        current?.Dispose();
        gate.Dispose();
    }
}

internal sealed class EngineProcess : IDisposable
{
    private readonly Process process;
    private readonly SemaphoreSlim writer = new(1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> replies = new();
    private long sequence;
    private int disposed;

    public EngineProcess(Process process, string settingsKey)
    {
        this.process = process;
        SettingsKey = settingsKey;
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        _ = ReadAsync();
    }

    public string SettingsKey { get; }
    public ConcurrentDictionary<int, JsonElement> Screens { get; } = new();
    public ConcurrentDictionary<string, Lazy<Task<CloudstreamExtension>>> Extensions { get; } = new(StringComparer.Ordinal);
    public bool Alive => Volatile.Read(ref disposed) == 0 && !process.HasExited;
    public long RssMiB
    {
        get
        {
            try { process.Refresh(); return process.WorkingSet64 / 1048576; }
            catch (InvalidOperationException) { return 0; }
        }
    }

    public async Task<JsonElement> CallAsync(string method, object parameters, TimeSpan deadline, CancellationToken ct)
    {
        if (!Alive) throw new IOException("Cloudstream engine stopped.");
        var id = Interlocked.Increment(ref sequence);
        var response = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        replies[id] = response;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(deadline);
        try
        {
            await writer.WaitAsync(timeout.Token);
            try
            {
                var line = JsonSerializer.Serialize(new { id, method, @params = parameters });
                await process.StandardInput.WriteLineAsync(line.AsMemory(), timeout.Token);
                await process.StandardInput.FlushAsync(timeout.Token);
            }
            finally { writer.Release(); }
            return await response.Task.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Cloudstream {method} timed out.");
        }
        finally { replies.TryRemove(id, out _); }
    }

    private async Task ReadAsync()
    {
        try
        {
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                using var message = JsonDocument.Parse(line);
                var eventName = CloudstreamJson.Text(message.RootElement, "event");
                var session = CloudstreamJson.Number(message.RootElement, "session");
                if (eventName == "ui" && session is { } opened) Screens[opened] = message.RootElement.Clone();
                if (eventName == "uiClosed" && session is { } closed) Screens.TryRemove(closed, out _);
                if (!message.RootElement.TryGetProperty("id", out var id) || !id.TryGetInt64(out var number)
                    || !replies.TryRemove(number, out var reply)) continue;
                if (message.RootElement.TryGetProperty("error", out _))
                    reply.TrySetException(new InvalidDataException("The Cloudstream extension returned an error."));
                else if (message.RootElement.TryGetProperty("result", out var result))
                    reply.TrySetResult(result.Clone());
                else reply.TrySetException(new InvalidDataException("Invalid Cloudstream response."));
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or JsonException) { }
        finally
        {
            Dispose();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        foreach (var pair in replies)
            pair.Value.TrySetException(new IOException("Cloudstream engine exited."));
        process.Dispose();
    }
}
