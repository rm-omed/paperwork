using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Paperwork;

internal sealed class Engine
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string worker = Path.Combine(AppContext.BaseDirectory, "engine", "worker.py");
    private readonly Lazy<string> python = new(FindPython);

    public async Task<JsonElement> RunAsync(object request, CancellationToken cancellation, IProgress<string>? progress = null)
    {
        var start = new ProcessStartInfo(python.Value)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        start.ArgumentList.Add("-B");
        start.ArgumentList.Add(worker);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the processing engine.");
        using var registration = cancellation.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        });
        var stdout = process.StandardOutput.ReadToEndAsync(cancellation);
        var stderr = ReadDiagnosticsAsync(process.StandardError, progress, cancellation);
        try
        {
            await process.StandardInput.WriteAsync(JsonSerializer.Serialize(request, JsonOptions).AsMemory(), cancellation);
        }
        catch (IOException) when (!cancellation.IsCancellationRequested) { }
        finally
        {
            process.StandardInput.Close();
        }
        await process.WaitForExitAsync(cancellation);
        var response = await stdout;
        var errorOutput = await stderr;
        if (string.IsNullOrWhiteSpace(response))
        {
            var lastLine = errorOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim();
            throw new InvalidOperationException($"The processing engine could not start. {lastLine}");
        }
        using var json = JsonDocument.Parse(response);
        if (!json.RootElement.GetProperty("ok").GetBoolean())
            throw new InvalidOperationException(json.RootElement.GetProperty("error").GetString());
        return json.RootElement.GetProperty("data").Clone();
    }

    private static async Task<string> ReadDiagnosticsAsync(StreamReader reader, IProgress<string>? progress, CancellationToken cancellation)
    {
        const string prefix = "progress\t";
        var diagnostics = new StringBuilder();
        while (await reader.ReadLineAsync(cancellation) is { } line)
        {
            if (line.StartsWith(prefix, StringComparison.Ordinal))
                progress?.Report(line[prefix.Length..]);
            else
                diagnostics.AppendLine(line);
        }
        return diagnostics.ToString();
    }

    private static string FindPython()
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "runtime", "python", "python.exe");
        if (File.Exists(bundled))
            return bundled;

        var configured = Environment.GetEnvironmentVariable("PAPERWORK_PYTHON");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (File.Exists(configured)) return configured;
            throw new InvalidOperationException("PAPERWORK_PYTHON points to a Python executable that could not be found.");
        }

        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var environment = Path.Combine(directory.FullName, ".venv");
            var candidate = Path.Combine(environment, "Scripts", "python.exe");
            if (File.Exists(candidate) && Directory.Exists(Path.Combine(environment, "Lib", "site-packages", "pypdfium2")))
                return candidate;
        }

        // The existing desktop runtime can process PDFs without a dependency download.
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var folder = entry.Trim().Trim('"');
            if (!Directory.Exists(folder)) continue;
            for (var directory = new DirectoryInfo(folder); directory is not null; directory = directory.Parent)
            {
                if (!directory.Name.Equals("dependencies", StringComparison.OrdinalIgnoreCase)) continue;
                var candidate = Path.Combine(directory.FullName, "python", "python.exe");
                var packages = Path.Combine(directory.FullName, "python", "Lib", "site-packages");
                if (File.Exists(candidate) && Directory.Exists(Path.Combine(packages, "pypdfium2")))
                    return candidate;
                break;
            }
        }

        throw new InvalidOperationException(
            "Paperwork needs its processing engine. Run Setup Paperwork.cmd, then open the app again.");
    }
}

internal static class WindowsScanner
{
    private const string PngFormat = "{B96B3CAF-0728-11D3-9D7B-0000F81EF32E}";

    public static Task<bool> AcquireAsync(string destination)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.SetResult(Acquire(destination));
            }
            catch (COMException error)
            {
                var message = error.HResult switch
                {
                    unchecked((int)0x80210015) => "Windows Image Acquisition did not find a scanner. Connect it and install the manufacturer's WIA driver.",
                    unchecked((int)0x80070005) => "Windows denied access to Image Acquisition. Check the Windows Image Acquisition service and scanner driver.",
                    unchecked((int)0x80040154) => "Windows Image Acquisition is unavailable on this PC.",
                    _ => $"Windows could not scan the page. Check the scanner and try again. ({error.HResult:X8})"
                };
                completion.SetException(new InvalidOperationException(message, error));
            }
            catch (Exception error) { completion.SetException(error); }
        }) { IsBackground = true, Name = "Windows Image Acquisition" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static bool Acquire(string destination)
    {
        var managerType = Type.GetTypeFromProgID("WIA.DeviceManager", throwOnError: true)!;
        dynamic manager = Activator.CreateInstance(managerType)!;
        bool hasScanner = false;
        foreach (dynamic device in manager.DeviceInfos)
        {
            if ((int)device.Type != 1) continue;
            hasScanner = true;
            break;
        }
        if (!hasScanner)
            throw new InvalidOperationException("Windows Image Acquisition did not find a scanner. Connect it and install the manufacturer's WIA driver.");

        var dialogType = Type.GetTypeFromProgID("WIA.CommonDialog", throwOnError: true)!;
        dynamic dialog = Activator.CreateInstance(dialogType)!;
        dynamic? image = dialog.ShowAcquireImage(1, 0, 131072, PngFormat, true, true, false);
        if (image is null) return false;
        image.SaveFile(destination);
        return File.Exists(destination);
    }
}
