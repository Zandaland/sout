using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Sout.Core.Shared;

namespace Sout.CLI;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        bool asJson = args.Any(a => a == "--json");
        bool noLaunch = args.Any(a => a == "--no-launch");
        var cleanArgs = args.Where(a => a is not ("--json" or "--no-launch")).ToArray();

        if (cleanArgs.Length == 0 || cleanArgs[0] is "-h" or "--help" or "help")
        {
            PrintHelp();
            return 0;
        }

        string method;
        var paramObj = new JsonObject();

        try
        {
            (method, paramObj) = ParseCommand(cleanArgs);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"Usage error: {ex.Message}");
            return 2;
        }

        var paths = new AppPaths();
        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["protocol"] = 1,
            ["id"] = 1,
            ["method"] = method,
            ["params"] = paramObj
        };

        try
        {
            using var pipe = await ConnectWithAutoLaunchAsync(paths.PipeName, noLaunch);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);

            await writer.WriteLineAsync(request.ToJsonString());
            var line = await reader.ReadLineAsync();
            if (string.IsNullOrWhiteSpace(line))
            {
                Console.Error.WriteLine("Empty response from Sout.");
                return 1;
            }

            var doc = JsonNode.Parse(line)?.AsObject();
            if (doc?["error"] is JsonObject err)
            {
                if (asJson) Console.WriteLine(doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                else Console.Error.WriteLine($"Error ({err["code"]}): {err["message"]}");
                return 1;
            }

            var result = doc?["result"];
            if (asJson)
            {
                Console.WriteLine(result?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? "{}");
            }
            else
            {
                Console.WriteLine(FormatHumanReadable(result));
            }
            return 0;
        }
        catch (TimeoutException)
        {
            Console.Error.WriteLine("Could not connect to Sout. Make sure Sout is running.");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Connection failed: {ex.Message}");
            return 1;
        }
    }

    private static async Task<NamedPipeClientStream> ConnectWithAutoLaunchAsync(string pipeName, bool noLaunch)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
        try
        {
            await pipe.ConnectAsync(noLaunch ? 3000 : 800);
            return pipe;
        }
        catch (TimeoutException) when (!noLaunch)
        {
            pipe.Dispose();
            TryLaunchSoutBackground();

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                var retryPipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
                try
                {
                    await retryPipe.ConnectAsync(400);
                    return retryPipe;
                }
                catch (TimeoutException)
                {
                    retryPipe.Dispose();
                    await Task.Delay(200);
                }
            }
            throw new TimeoutException("Timed out waiting for Sout to start.");
        }
    }

    private static void TryLaunchSoutBackground()
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new[]
        {
            Path.Combine(baseDir, "Sout.exe"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "Sout.exe"))
        };

        var exe = candidates.FirstOrDefault(File.Exists);
        if (exe is null) return;

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = exe,
                Arguments = "--launched-by-cli",
                UseShellExecute = false
            });
        }
        catch { }
    }

    public static string FormatHumanReadable(JsonNode? node, int indent = 0)
    {
        if (node is null) return "OK";
        var pad = new string(' ', indent * 2);

        if (node is JsonValue val)
            return val.ToString();

        if (node is JsonArray arr)
        {
            if (arr.Count == 0) return "(none)";
            var sb = new StringBuilder();
            foreach (var item in arr)
            {
                if (item is JsonObject obj)
                {
                    var parts = obj.Select(kv => $"{kv.Key}={kv.Value?.ToString() ?? ""}");
                    sb.AppendLine($"{pad}- {string.Join(" | ", parts)}");
                }
                else
                {
                    sb.AppendLine($"{pad}- {item?.ToString()}");
                }
            }
            return sb.ToString().TrimEnd();
        }

        if (node is JsonObject objNode)
        {
            var sb = new StringBuilder();
            foreach (var kv in objNode)
            {
                if (kv.Value is JsonArray or JsonObject)
                {
                    sb.AppendLine($"{pad}{kv.Key}:");
                    sb.AppendLine(FormatHumanReadable(kv.Value, indent + 1));
                }
                else
                {
                    sb.AppendLine($"{pad}{kv.Key}: {kv.Value?.ToString() ?? ""}");
                }
            }
            return sb.ToString().TrimEnd();
        }

        return node.ToJsonString();
    }

    private static (string Method, JsonObject Params) ParseCommand(string[] args)
    {
        var p = new JsonObject();
        var cmd = args[0].ToLowerInvariant();
        string? sub = args.Length > 1 ? args[1].ToLowerInvariant() : null;

        return (cmd, sub) switch
        {
            ("status", _) => ("app.status", p),
            ("version", _) => ("app.version", p),
            ("open", _) => ("app.open", new JsonObject { ["page"] = sub ?? "dashboard" }),

            ("history", "list") => ("history.list", p),
            ("history", "show") => ("history.show", new JsonObject { ["id"] = args.Length > 2 ? args[2] : "last" }),
            ("history", "search") => ("history.search", new JsonObject { ["query"] = args.Length > 2 ? string.Join(' ', args.Skip(2)) : "" }),

            ("meetings", "list") => ("meetings.list", p),
            ("meetings", "show") => ("meetings.show", new JsonObject { ["id"] = args.Length > 2 ? args[2] : "latest" }),
            ("meetings", "search") => ("meetings.search", new JsonObject { ["query"] = args.Length > 2 ? string.Join(' ', args.Skip(2)) : "" }),
            ("meetings", "rename") when args.Length >= 4 => ("meetings.rename", new JsonObject { ["id"] = args[2], ["title"] = string.Join(' ', args.Skip(3)) }),
            ("meetings", "notes") when args.Length >= 4 && args[2] == "append" => ("meetings.notes.append", new JsonObject { ["id"] = args[3], ["text"] = string.Join(' ', args.Skip(4)) }),

            ("prompts", "list") => ("prompts.list", p),
            ("prompts", "show") => ("prompts.show", new JsonObject { ["target"] = args.Length > 2 ? args[2] : "api" }),
            ("prompts", "set") when args.Length >= 4 => ("prompts.set", new JsonObject { ["target"] = args[2], ["prompt"] = string.Join(' ', args.Skip(3)) }),
            ("prompts", "reset") when args.Length >= 3 => ("prompts.reset", new JsonObject { ["target"] = args[2] }),

            ("vocabulary", "list") => ("vocabulary.list", p),
            ("vocabulary", "add") when args.Length >= 3 => ("vocabulary.add", new JsonObject { ["term"] = string.Join(' ', args.Skip(2)) }),
            ("vocabulary", "remove") when args.Length >= 3 => ("vocabulary.remove", new JsonObject { ["term"] = string.Join(' ', args.Skip(2)) }),

            ("templates", "list") => ("templates.list", p),
            ("templates", "show") => ("templates.show", new JsonObject { ["id"] = args.Length > 2 ? args[2] : "general" }),

            ("settings", "list") => ("settings.list", p),
            ("settings", "get") when args.Length >= 3 => ("settings.get", new JsonObject { ["key"] = args[2] }),
            ("settings", "set") when args.Length >= 4 => ("settings.set", new JsonObject { ["key"] = args[2], ["value"] = args[3] }),

            ("dictate", "start") => ("dictate.start", p),
            ("dictate", "stop") => ("dictate.stop", p),
            ("meeting", "start") => ("meeting.start", args.Length > 2 ? new JsonObject { ["title"] = string.Join(' ', args.Skip(2)) } : p),
            ("meeting", "stop") => ("meeting.stop", p),

            _ => throw new ArgumentException($"Unknown command '{string.Join(' ', args)}'. Run 'sout-cli --help'.")
        };
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
            sout-cli — Command-line interface for Sout on Windows

            Usage:
              sout-cli status | version | open [dashboard|meetings|models|magic|settings]
              sout-cli history list | show [id|last] | search <query>
              sout-cli meetings list | show [id|latest] | search <query> | rename <id> <title>
              sout-cli meetings notes append <id> <text>
              sout-cli prompts list | show [api|local-gemma|app:<exe>] | set <target> <text> | reset <target>
              sout-cli vocabulary list | add <term> | remove <term>
              sout-cli templates list | show [id]
              sout-cli settings list | get <key> | set <key> <value>
              sout-cli dictate start | stop
              sout-cli meeting start [title] | stop

            Global flags:
              --json       Print formatted JSON output
              --no-launch  Do not auto-launch Sout.exe if not running
            """);
    }
}
