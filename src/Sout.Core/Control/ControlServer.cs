using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Sout.Core.App;
using Sout.Core.MagicFormat;
using Sout.Core.Meetings;
using Sout.Core.Settings;

namespace Sout.Core.Control;

/// <summary>
/// Windows Named Pipe JSON-RPC 2.0 server mirroring Sout's Unix domain socket control protocol (protocol v1).
/// </summary>
public sealed class ControlServer : IDisposable
{
    private readonly AppState _state;
    private readonly ControlRouter _router;
    private CancellationTokenSource? _cts;
    private Task? _listenTask;

    public ControlServer(AppState state)
    {
        _state = state;
        _router = new ControlRouter(state);
    }

    public void Start()
    {
        if (_cts is not null) return;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        _listenTask = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                NamedPipeServerStream? server = null;
                try
                {
                    server = new NamedPipeServerStream(
                        _state.Paths.PipeName,
                        PipeDirection.InOut,
                        NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                    await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                    var connected = server;
                    server = null; // Ownership transferred to handler task
                    _ = Task.Run(() => HandleConnectionAndDisposeAsync(connected, token), token);
                }
                catch (OperationCanceledException)
                {
                    server?.Dispose();
                    break;
                }
                catch (Exception ex)
                {
                    server?.Dispose();
                    _state.Logger.Warn("ControlServer", $"Pipe loop error: {ex.Message}");
                    try { await Task.Delay(250, token).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                }
            }
        }, token);
    }

    private async Task HandleConnectionAndDisposeAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        try
        {
            using (pipe)
            using (var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true))
            using (var writer = new StreamWriter(pipe, new UTF8Encoding(false), bufferSize: 4096, leaveOpen: true) { AutoFlush = true })
            {
                while (!ct.IsCancellationRequested && pipe.IsConnected)
                {
                    using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    idleCts.CancelAfter(TimeSpan.FromSeconds(30));

                    string? line;
                    try
                    {
                        line = await reader.ReadLineAsync(idleCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    if (line is null) break; // Client closed pipe
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    var responseJson = _router.HandleJsonRpcLine(line);
                    await writer.WriteLineAsync(responseJson.AsMemory(), ct).ConfigureAwait(false);
                }
            }
        }
        catch (IOException)
        {
            // Client disconnected abruptly
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _state.Logger.Warn("ControlServer", $"Connection error: {ex.Message}");
        }
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }

    public void Dispose() => Stop();
}

/// <summary>
/// Routes all 24 Sout CLI JSON-RPC methods with access gate enforcement.
/// </summary>
public sealed class ControlRouter
{
    private readonly AppState _state;

    public ControlRouter(AppState state)
    {
        _state = state;
    }

    public string HandleJsonRpcLine(string requestLine)
    {
        JsonNode? idNode = null;
        try
        {
            var root = JsonNode.Parse(requestLine)?.AsObject();
            if (root is null) return ErrorJson(null, "invalid_request", "Expected JSON object.");
            idNode = root["id"]?.DeepClone();
            var method = root["method"]?.GetValue<string>() ?? "";
            var paramsObj = root["params"] as JsonObject ?? new JsonObject();

            bool isLocalActivation = method == "app.open" &&
                string.Equals(idNode?.ToString(), "activate", StringComparison.Ordinal);

            if (!_state.GeneralSettings.CommandLineAccessEnabled &&
                !isLocalActivation &&
                method is not ("app.status" or "app.version"))
            {
                return ErrorJson(idNode, "access_off", "Command-line access is disabled. Enable it in Settings > General.");
            }

            var result = Dispatch(method, paramsObj);
            return SuccessJson(idNode, result);
        }
        catch (ControlErrorException ex)
        {
            return ErrorJson(idNode, ex.Code, ex.Message);
        }
        catch (Exception ex)
        {
            return ErrorJson(idNode, "internal_error", ex.Message);
        }
    }

    private JsonNode Dispatch(string method, JsonObject p) => method switch
    {
        "app.version" => new JsonObject
        {
            ["version"] = AppState.AppVersion,
            ["platform"] = "windows",
            ["protocol"] = 1
        },
        "app.status" => new JsonObject
        {
            ["phase"] = _state.Phase.ToString().ToLowerInvariant(),
            ["model"] = _state.Transcription.LoadedModel?.Id ?? _state.GeneralSettings.SelectedAsrModelId,
            ["magic_format_enabled"] = _state.LlmSettings.Enabled,
            ["cli_access_enabled"] = _state.GeneralSettings.CommandLineAccessEnabled,
            ["active_meeting_id"] = _state.ActiveMeeting?.Id.ToString("D"),
            ["lifetime_sessions"] = _state.Stats.LifetimeSessions,
            ["lifetime_words"] = _state.Stats.LifetimeWords
        },
        "app.open" => HandleAppOpen(p),

        "history.list" => HandleHistoryList(p),
        "history.show" => HandleHistoryShow(p),
        "history.search" => HandleHistorySearch(p),

        "meetings.list" => HandleMeetingsList(p),
        "meetings.show" => HandleMeetingsShow(p),
        "meetings.search" => HandleMeetingsSearch(p),
        "meetings.rename" => HandleMeetingsRename(p),
        "meetings.notes.append" => HandleMeetingsNotesAppend(p),

        "prompts.list" => HandlePromptsList(),
        "prompts.show" => HandlePromptsShow(p),
        "prompts.set" => HandlePromptsSet(p),
        "prompts.reset" => HandlePromptsReset(p),

        "vocabulary.list" => HandleVocabularyList(),
        "vocabulary.add" => HandleVocabularyAdd(p),
        "vocabulary.remove" => HandleVocabularyRemove(p),

        "templates.list" => HandleTemplatesList(),
        "templates.show" => HandleTemplatesShow(p),
        "templates.set" => HandleTemplatesSet(p),

        "settings.list" => HandleSettingsList(),
        "settings.get" => HandleSettingsGet(p),
        "settings.set" => HandleSettingsSet(p),

        "dictate.start" => HandleDictateStart(),
        "dictate.stop" => HandleDictateStop(),
        "meeting.start" => HandleMeetingStart(p),
        "meeting.stop" => HandleMeetingStop(),

        _ => throw new ControlErrorException("method_not_found", $"Unknown method '{method}'.")
    };

    private JsonNode HandleAppOpen(JsonObject p)
    {
        var page = p["page"]?.GetValue<string>() ?? "dashboard";
        _state.RequestOpenPage(page);
        return new JsonObject { ["opened"] = page };
    }

    private JsonNode HandleHistoryList(JsonObject p)
    {
        int limit = p["limit"]?.GetValue<int>() ?? 20;
        bool all = p["all"]?.GetValue<bool>() ?? false;
        string? app = p["app"]?.GetValue<string>();

        var query = _state.History.Items.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(app))
        {
            query = query.Where(r => (r.AppProcessName ?? "").Contains(app, StringComparison.OrdinalIgnoreCase));
        }
        if (!all) query = query.Take(Math.Max(1, limit));

        var arr = new JsonArray();
        foreach (var item in query)
        {
            arr.Add(new JsonObject
            {
                ["id"] = item.Id.ToString("D"),
                ["created_at"] = item.CreatedAt.ToString("O"),
                ["text"] = item.Text,
                ["word_count"] = item.WordCount,
                ["duration_seconds"] = item.DurationSeconds,
                ["was_llm_polished"] = item.WasLlmPolished,
                ["app"] = item.AppProcessName
            });
        }
        return new JsonObject { ["items"] = arr };
    }

    private JsonNode HandleHistoryShow(JsonObject p)
    {
        var id = p["id"]?.GetValue<string>() ?? "last";
        var item = _state.History.FindByPrefix(id) ?? throw new ControlErrorException("not_found", $"Transcript '{id}' not found.");
        return new JsonObject
        {
            ["id"] = item.Id.ToString("D"),
            ["created_at"] = item.CreatedAt.ToString("O"),
            ["text"] = item.Text,
            ["raw_text"] = item.RawText,
            ["word_count"] = item.WordCount,
            ["duration_seconds"] = item.DurationSeconds,
            ["was_llm_polished"] = item.WasLlmPolished,
            ["app"] = item.AppProcessName
        };
    }

    private JsonNode HandleHistorySearch(JsonObject p)
    {
        var q = p["query"]?.GetValue<string>() ?? "";
        var matches = Library.TranscriptBrowser.Filter(_state.History.Items, q).Take(50);
        var arr = new JsonArray();
        foreach (var item in matches)
        {
            arr.Add(new JsonObject
            {
                ["id"] = item.Id.ToString("D"),
                ["created_at"] = item.CreatedAt.ToString("O"),
                ["text"] = item.Text,
                ["app"] = item.AppProcessName
            });
        }
        return new JsonObject { ["items"] = arr };
    }

    private JsonNode HandleMeetingsList(JsonObject p)
    {
        int limit = p["limit"]?.GetValue<int>() ?? 20;
        bool all = p["all"]?.GetValue<bool>() ?? false;
        var list = _state.MeetingStore.ListRecords();
        if (!all) list = list.Take(Math.Max(1, limit)).ToList();

        var arr = new JsonArray();
        foreach (var m in list)
        {
            arr.Add(new JsonObject
            {
                ["id"] = m.Id.ToString("D"),
                ["title"] = m.Title,
                ["started_at"] = m.StartedAt.ToString("O"),
                ["ended_at"] = m.EndedAt?.ToString("O"),
                ["status"] = m.Status.ToString().ToLowerInvariant(),
                ["call_app"] = m.CallAppName
            });
        }
        return new JsonObject { ["items"] = arr };
    }

    private JsonNode HandleMeetingsShow(JsonObject p)
    {
        var id = p["id"]?.GetValue<string>() ?? "latest";
        var rec = _state.MeetingStore.FindByPrefix(id) ?? throw new ControlErrorException("not_found", $"Meeting '{id}' not found.");
        var segments = _state.MeetingStore.LoadSegments(rec.Id);
        return new JsonObject
        {
            ["id"] = rec.Id.ToString("D"),
            ["title"] = rec.Title,
            ["started_at"] = rec.StartedAt.ToString("O"),
            ["status"] = rec.Status.ToString().ToLowerInvariant(),
            ["summary"] = _state.MeetingStore.LoadSummary(rec.Id),
            ["notes"] = _state.MeetingStore.LoadNotes(rec.Id),
            ["transcript"] = MeetingTranscriptFormatter.FormatTurns(segments, rec.HasCallTrack)
        };
    }

    private JsonNode HandleMeetingsSearch(JsonObject p)
    {
        var q = p["query"]?.GetValue<string>() ?? "";
        var arr = new JsonArray();
        foreach (var m in _state.MeetingStore.ListRecords())
        {
            var summary = _state.MeetingStore.LoadSummary(m.Id);
            var notes = _state.MeetingStore.LoadNotes(m.Id);
            var turns = MeetingTranscriptFormatter.FormatTurns(_state.MeetingStore.LoadSegments(m.Id), m.HasCallTrack);
            if (m.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                summary.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                notes.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                turns.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                arr.Add(new JsonObject { ["id"] = m.Id.ToString("D"), ["title"] = m.Title, ["started_at"] = m.StartedAt.ToString("O") });
            }
        }
        return new JsonObject { ["items"] = arr };
    }

    private JsonNode HandleMeetingsRename(JsonObject p)
    {
        var id = p["id"]?.GetValue<string>() ?? "";
        var title = p["title"]?.GetValue<string>()?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(title)) throw new ControlErrorException("invalid_params", "Title cannot be empty.");
        var rec = _state.MeetingStore.FindByPrefix(id) ?? throw new ControlErrorException("not_found", $"Meeting '{id}' not found.");
        rec.Title = title;
        rec.TitleSource = "user";
        _state.MeetingStore.SaveRecord(rec);
        return new JsonObject { ["id"] = rec.Id.ToString("D"), ["title"] = rec.Title };
    }

    private JsonNode HandleMeetingsNotesAppend(JsonObject p)
    {
        var id = p["id"]?.GetValue<string>() ?? "latest";
        var text = p["text"]?.GetValue<string>() ?? "";
        var rec = _state.MeetingStore.FindByPrefix(id) ?? throw new ControlErrorException("not_found", $"Meeting '{id}' not found.");
        var existing = _state.MeetingStore.LoadNotes(rec.Id);
        var updated = string.IsNullOrWhiteSpace(existing) ? text : existing.TrimEnd() + "\n" + text;
        _state.MeetingStore.SaveNotes(rec.Id, updated);
        return new JsonObject { ["id"] = rec.Id.ToString("D"), ["notes_length"] = updated.Length };
    }

    private JsonNode HandlePromptsList()
    {
        var arr = new JsonArray { "local-gemma", "api" };
        foreach (var app in _state.LlmSettings.AppPrompts)
        {
            arr.Add($"app:{app.ProcessName}");
        }
        return new JsonObject { ["targets"] = arr };
    }

    private JsonNode HandlePromptsShow(JsonObject p)
    {
        var target = p["target"]?.GetValue<string>() ?? "api";
        if (target == "local-gemma") return new JsonObject { ["target"] = target, ["prompt"] = _state.LlmSettings.LocalGemmaPrompt };
        if (target == "api") return new JsonObject { ["target"] = target, ["prompt"] = _state.LlmSettings.ApiSystemPrompt };
        if (target.StartsWith("app:", StringComparison.OrdinalIgnoreCase))
        {
            var proc = target[4..];
            var found = _state.LlmSettings.FindAppPrompt(proc) ?? "";
            return new JsonObject { ["target"] = target, ["prompt"] = found };
        }
        throw new ControlErrorException("invalid_params", $"Unknown prompt target '{target}'.");
    }

    private JsonNode HandlePromptsSet(JsonObject p)
    {
        var target = p["target"]?.GetValue<string>() ?? "";
        var prompt = p["prompt"]?.GetValue<string>() ?? "";
        if (target == "local-gemma") _state.LlmSettings.LocalGemmaPrompt = prompt;
        else if (target == "api") _state.LlmSettings.ApiSystemPrompt = prompt;
        else if (target.StartsWith("app:", StringComparison.OrdinalIgnoreCase))
        {
            var proc = target[4..].Trim();
            var existing = _state.LlmSettings.AppPrompts.FirstOrDefault(a => a.ProcessName.Equals(proc, StringComparison.OrdinalIgnoreCase));
            if (existing is not null) existing.Prompt = prompt;
            else _state.LlmSettings.AppPrompts.Add(new AppPromptBinding { ProcessName = proc, AppDisplayName = proc, Prompt = prompt });
        }
        else throw new ControlErrorException("invalid_params", $"Unknown prompt target '{target}'.");
        _state.SaveLlmSettings();
        return new JsonObject { ["target"] = target, ["saved"] = true };
    }

    private JsonNode HandlePromptsReset(JsonObject p)
    {
        var target = p["target"]?.GetValue<string>() ?? "";
        if (target == "local-gemma") _state.LlmSettings.LocalGemmaPrompt = LlmSettings.DefaultLocalGemmaPrompt;
        else if (target == "api") _state.LlmSettings.ApiSystemPrompt = LlmSettings.DefaultApiSystemPrompt;
        else if (target.StartsWith("app:", StringComparison.OrdinalIgnoreCase))
        {
            var proc = target[4..].Trim();
            _state.LlmSettings.AppPrompts.RemoveAll(a => a.ProcessName.Equals(proc, StringComparison.OrdinalIgnoreCase));
        }
        else throw new ControlErrorException("invalid_params", $"Unknown prompt target '{target}'.");
        _state.SaveLlmSettings();
        return new JsonObject { ["target"] = target, ["reset"] = true };
    }

    private JsonNode HandleVocabularyList()
    {
        var arr = new JsonArray();
        foreach (var term in _state.LlmSettings.AllVocabularyTerms()) arr.Add(term);
        return new JsonObject { ["terms"] = arr };
    }

    private JsonNode HandleVocabularyAdd(JsonObject p)
    {
        var term = p["term"]?.GetValue<string>() ?? "";
        bool added = _state.LlmSettings.AddVocabularyTerm(term);
        if (added) _state.SaveLlmSettings();
        return new JsonObject { ["term"] = term, ["added"] = added };
    }

    private JsonNode HandleVocabularyRemove(JsonObject p)
    {
        var term = p["term"]?.GetValue<string>() ?? "";
        bool removed = _state.LlmSettings.RemoveVocabularyTerm(term);
        if (removed) _state.SaveLlmSettings();
        return new JsonObject { ["term"] = term, ["removed"] = removed };
    }

    private JsonNode HandleTemplatesList()
    {
        var arr = new JsonArray();
        foreach (var t in _state.MeetingTemplates.List())
        {
            arr.Add(new JsonObject { ["id"] = t.Id, ["name"] = t.Name, ["built_in"] = t.IsBuiltIn });
        }
        return new JsonObject { ["templates"] = arr };
    }

    private JsonNode HandleTemplatesShow(JsonObject p)
    {
        var id = p["id"]?.GetValue<string>() ?? "general";
        var t = _state.MeetingTemplates.Find(id);
        return new JsonObject { ["id"] = t.Id, ["name"] = t.Name, ["instructions"] = t.Instructions };
    }

    private JsonNode HandleTemplatesSet(JsonObject p)
    {
        var id = p["id"]?.GetValue<string>()?.Trim() ?? "";
        var name = p["name"]?.GetValue<string>()?.Trim() ?? id;
        var instructions = p["instructions"]?.GetValue<string>() ?? "";
        if (string.IsNullOrWhiteSpace(id)) throw new ControlErrorException("invalid_params", "Template id required.");
        _state.MeetingTemplates.SaveOverride(new MeetingTemplate { Id = id, Name = name, Instructions = instructions, IsBuiltIn = false });
        return new JsonObject { ["id"] = id, ["saved"] = true };
    }

    private JsonNode HandleSettingsList() => new JsonObject
    {
        ["sound_feedback"] = _state.GeneralSettings.SoundFeedbackEnabled,
        ["auto_submit"] = _state.GeneralSettings.AutoSubmitEnabled,
        ["live_preview"] = _state.GeneralSettings.LiveTranscriptionPreviewEnabled,
        ["hide_indicator_when_idle"] = _state.GeneralSettings.HideFloatingIndicatorWhenIdle,
        ["appearance"] = _state.GeneralSettings.Appearance.ToString().ToLowerInvariant(),
        ["speech_model"] = _state.GeneralSettings.SelectedAsrModelId,
        ["magic_format_enabled"] = _state.LlmSettings.Enabled
    };

    private JsonNode HandleSettingsGet(JsonObject p)
    {
        var key = p["key"]?.GetValue<string>() ?? "";
        var all = HandleSettingsList().AsObject();
        if (!all.TryGetPropertyValue(key, out var val))
            throw new ControlErrorException("not_found", $"Unknown setting '{key}'.");
        return new JsonObject { ["key"] = key, ["value"] = val?.DeepClone() };
    }

    private JsonNode HandleSettingsSet(JsonObject p)
    {
        var key = p["key"]?.GetValue<string>() ?? "";
        var val = p["value"]?.GetValue<string>() ?? "";
        bool BoolVal() => val.Equals("true", StringComparison.OrdinalIgnoreCase) || val.Equals("on", StringComparison.OrdinalIgnoreCase) || val == "1";

        switch (key)
        {
            case "sound_feedback": _state.GeneralSettings.SoundFeedbackEnabled = BoolVal(); _state.SaveGeneralSettings(); break;
            case "auto_submit": _state.GeneralSettings.AutoSubmitEnabled = BoolVal(); _state.SaveGeneralSettings(); break;
            case "live_preview": _state.GeneralSettings.LiveTranscriptionPreviewEnabled = BoolVal(); _state.SaveGeneralSettings(); break;
            case "hide_indicator_when_idle": _state.GeneralSettings.HideFloatingIndicatorWhenIdle = BoolVal(); _state.SaveGeneralSettings(); break;
            case "magic_format_enabled": _state.LlmSettings.Enabled = BoolVal(); _state.SaveLlmSettings(); break;
            default: throw new ControlErrorException("invalid_params", $"Setting '{key}' cannot be modified via CLI.");
        }
        return new JsonObject { ["key"] = key, ["value"] = val };
    }

    private JsonNode HandleDictateStart()
    {
        if (_state.Phase == AppPhase.Recording)
            return new JsonObject { ["status"] = "already_recording" };
        if (_state.Phase != AppPhase.Ready)
            throw new ControlErrorException("not_ready", $"Cannot start dictation while phase is {_state.Phase}.");
        _state.StartDictation(DictationDestination.SystemInsertion, IndicatorKind.ListeningManual);
        return new JsonObject { ["status"] = "recording" };
    }

    private JsonNode HandleDictateStop()
    {
        if (_state.Phase != AppPhase.Recording)
            return new JsonObject { ["status"] = "not_recording" };
        _ = _state.StopAndTranscribeAsync();
        return new JsonObject { ["status"] = "stopping" };
    }

    private JsonNode HandleMeetingStart(JsonObject p)
    {
        var title = p["title"]?.GetValue<string>();
        var rec = _state.StartMeeting(title);
        return new JsonObject
        {
            ["id"] = rec.Id.ToString("D"),
            ["title"] = rec.Title,
            ["status"] = rec.Status.ToString().ToLowerInvariant()
        };
    }

    private JsonNode HandleMeetingStop()
    {
        var active = _state.ActiveMeeting;
        if (active is null)
            return new JsonObject { ["status"] = "no_active_meeting" };
        var id = active.Id.ToString("D");
        _ = _state.StopMeetingAndProcessAsync();
        return new JsonObject { ["id"] = id, ["status"] = "stopping" };
    }

    private static string SuccessJson(JsonNode? id, JsonNode result) => new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["result"] = result
    }.ToJsonString();

    private static string ErrorJson(JsonNode? id, string code, string message) => new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message
        }
    }.ToJsonString();
}

public sealed class ControlErrorException : Exception
{
    public string Code { get; }
    public ControlErrorException(string code, string message) : base(message) => Code = code;
}
