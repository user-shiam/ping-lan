using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Ping.Core;

/// <summary>
/// The Model Context Protocol server that Claude, Codex and similar assistants start with <c>--mcp</c>. It speaks JSON-RPC, one message
/// per line, and passes each request to the running Ping. It holds no keys and never opens Ping's data.
/// </summary>
public static class AssistantHelper
{
    public const string Argument = "--mcp";
    private static readonly string[] Versions = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];

    public static async Task RunAsync(string dataDirectory, Stream input, Stream output, CancellationToken ct = default)
    {
        var utf8 = new UTF8Encoding(false);
        using var reader = new StreamReader(input, utf8, false, 4096, true);
        var writing = new SemaphoreSlim(1);
        var active = new List<Task>();
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            active.RemoveAll(t => t.IsCompleted);
            // Requests run side by side, so a large file does not leave the assistant without an answer to anything else.
            active.Add(AnswerAsync(line));
        }
        await Task.WhenAll(active);

        async Task AnswerAsync(string line)
        {
            if (await HandleAsync(dataDirectory, line, ct) is not { } answer) return;
            await writing.WaitAsync(ct);
            try { await output.WriteAsync(utf8.GetBytes(answer.ToJsonString() + "\n"), ct); await output.FlushAsync(ct); }
            catch (IOException) { } // The assistant closed.
            finally { writing.Release(); }
        }
    }

    private static async Task<JsonObject?> HandleAsync(string dataDirectory, string line, CancellationToken ct)
    {
        JsonNode? id = null;
        try
        {
            if (JsonNode.Parse(line) is not JsonObject request) return Error(null, -32600, "Invalid request.");
            id = request["id"]?.DeepClone();
            // Notifications have no id and get no answer.
            if (id is null) return null;
            var parameters = request["params"] as JsonObject;
            switch (Text(request, "method"))
            {
                case "initialize":
                    var asked = Text(parameters, "protocolVersion");
                    return Result(id, new JsonObject
                    {
                        ["protocolVersion"] = Versions.Contains(asked) ? asked : Versions[0],
                        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                        ["serverInfo"] = new JsonObject { ["name"] = "ping", ["title"] = "Ping", ["version"] = "1.0.5" },
                        ["instructions"] = "Sends text and files from this computer to the user's own paired devices over their local network. Send only what the user asked to send, to the device they named. If they did not name one and several are paired, ask. Ping asks the user to confirm each item in its own window, so tell them to look there."
                    });
                case "ping": return Result(id, []);
                case "tools/list": return Result(id, new JsonObject { ["tools"] = Tools() });
                case "tools/call":
                    var arguments = parameters?["arguments"] as JsonObject;
                    AssistantRequest? ask = Text(parameters, "name") switch
                    {
                        "list_devices" => new("list"),
                        "send_text" => new("text", Text(arguments, "device"), Text(arguments, "text"), arguments?["code"] is JsonValue code && code.TryGetValue(out bool isCode) && isCode),
                        "send_file" => new("file", Text(arguments, "device"), Path: Text(arguments, "path")),
                        _ => null
                    };
                    if (ask is null) return Error(id, -32602, "Unknown tool.");
                    var reply = await AssistantLink.AskAsync(dataDirectory, ask, ct);
                    return Result(id, new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = reply.Text }), ["isError"] = reply.Failed });
                default: return Error(id, -32601, "Method not found.");
            }
        }
        catch (JsonException) { return Error(null, -32700, "Invalid JSON."); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return Error(id, -32603, "Internal error: " + ex.GetType().Name); }
    }

    private static string? Text(JsonObject? from, string name) => from?[name] is JsonValue value && value.TryGetValue(out string? text) ? text : null;
    private static JsonObject Result(JsonNode id, JsonObject result) => new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
    private static JsonObject Error(JsonNode? id, int code, string message) => new() { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

    private static JsonArray Tools() => (JsonArray)JsonNode.Parse("""
        [
          {
            "name": "list_devices",
            "title": "List devices",
            "description": "Lists the devices paired with Ping, with their name, platform, id and whether they are online.",
            "inputSchema": { "type": "object", "properties": {}, "additionalProperties": false },
            "annotations": { "readOnlyHint": true, "openWorldHint": false }
          },
          {
            "name": "send_text",
            "title": "Send text",
            "description": "Sends a text message or code to one paired device, after the user confirms it in the Ping window within 45 seconds. If the device is offline, Ping delivers it later.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "device": { "type": "string", "description": "Device name or id from list_devices." },
                "text": { "type": "string", "description": "The text to send, up to 256 KiB." },
                "code": { "type": "boolean", "description": "True to show the text as code." }
              },
              "required": ["device", "text"],
              "additionalProperties": false
            },
            "annotations": { "readOnlyHint": false, "destructiveHint": false, "idempotentHint": false, "openWorldHint": true }
          },
          {
            "name": "send_file",
            "title": "Send file",
            "description": "Sends one file from this computer to one paired device, after the user confirms it in the Ping window within 45 seconds. If the device is offline, Ping delivers it later.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "device": { "type": "string", "description": "Device name or id from list_devices." },
                "path": { "type": "string", "description": "Full path of the file on this computer." }
              },
              "required": ["device", "path"],
              "additionalProperties": false
            },
            "annotations": { "readOnlyHint": false, "destructiveHint": false, "idempotentHint": false, "openWorldHint": true }
          }
        ]
        """)!;
}
