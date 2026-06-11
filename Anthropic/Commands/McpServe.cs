using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;

namespace Anthropic.Commands
{
    public class McpServe
    {
        private readonly string _protocolVersion = "2024-11-05";

        private readonly Dictionary<string, object> _serverInfo = new()
        {
            { "name", "dotnet-mcp-server" },
            { "version", "2.0.0" }
        };

        private readonly Dictionary<string, object> _capabilities = new()
        {
            { "tools", new { listChanged = true } },
            { "resources", new { subscribe = true, listChanged = true } },
            { "prompts", new { listChanged = true } },
            { "logging", new { } },
            { "experimental", new { } }
        };

        private readonly Dictionary<string, Dictionary<string, object>> _tools = new();
        private readonly Dictionary<string, Dictionary<string, object>> _resources = new();
        private readonly Dictionary<string, Dictionary<string, object>> _prompts = new();
        private readonly Dictionary<string, Dictionary<string, object>> _sessions = new();
        private int? _currentRequestId = null;

        private readonly IConfiguration _configuration;
        private readonly ILogger<McpServe> _logger;
        private readonly IWebHostEnvironment _env;
        private readonly EndpointDataSource _endpointDataSource;

        public McpServe(IConfiguration configuration, ILogger<McpServe> logger, IWebHostEnvironment env, EndpointDataSource endpointDataSource)
        {
            _configuration = configuration;
            _logger = logger;
            _env = env;
            _endpointDataSource = endpointDataSource;
            RegisterPrimitives();
        }

        public async Task HandleAsync(string transport = "stdio", int port = 8001)
        {
            if (transport == "sse")
            {
                await RunSseServerAsync(port);
            }
            else
            {
                await RunStdioServerAsync();
            }
        }

        // =========================================================
        // STDIO MODE
        // =========================================================
        private async Task RunStdioServerAsync()
        {
            Log("info", "DotNet MCP Server started in stdio mode");
            Log("info", $"Protocol: {_protocolVersion}");

            using var reader = new StreamReader(Console.OpenStandardInput());
            while (true)
            {
                var line = await reader.ReadLineAsync();
                if (line == null)
                {
                    await Task.Delay(10);
                    continue;
                }

                line = line.Trim();
                if (string.IsNullOrEmpty(line)) continue;

                try
                {
                    var request = JsonSerializer.Deserialize<Dictionary<string, object>>(line);
                    if (request == null)
                    {
                        SendError(null, -32700, "Parse error: Invalid JSON");
                        continue;
                    }

                    _currentRequestId = request.TryGetValue("id", out var idObj) ? int.Parse(idObj.ToString()!) : null;

                    if (!request.ContainsKey("id"))
                    {
                        HandleNotification(request);
                        continue;
                    }

                    var response = await HandleRequestAsync(request);
                    SendResponse(response);
                }
                catch (Exception ex)
                {
                    SendError(null, -32700, $"Parse error: {ex.Message}");
                }
            }
        }

        // =========================================================
        // SSE MODE
        // =========================================================
        private async Task RunSseServerAsync(int port)
        {
            Log("info", $"DotNet MCP Server starting on port {port} (SSE mode)");

            var listener = new TcpListener(IPAddress.Any, port);
            try
            {
                listener.Start();
                Log("info", $"MCP Server listening on http://127.0.0.1:{port}");
                Log("info", "Press Ctrl+C to stop");

                while (true)
                {
                    var client = await listener.AcceptTcpClientAsync();
                    _ = Task.Run(() => HandleHttpRequestAsync(client));
                }
            }
            catch (Exception ex)
            {
                Log("error", $"Failed to start server: {ex.Message}");
            }
            finally
            {
                listener.Stop();
            }
        }

        private async Task HandleHttpRequestAsync(TcpClient client)
        {
            using (client)
            {
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.UTF8, true, 8192, true);
                
                var rawRequest = new StringBuilder();
                string? line;
                int contentLength = 0;
                
                while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync()))
                {
                    rawRequest.AppendLine(line);
                    if (line.StartsWith("Content-Length: ", StringComparison.OrdinalIgnoreCase))
                    {
                        int.TryParse(line.Substring(16).Trim(), out contentLength);
                    }
                }

                if (rawRequest.Length == 0) return;

                var firstLine = rawRequest.ToString().Split('\n').FirstOrDefault()?.Trim();
                if (string.IsNullOrEmpty(firstLine)) return;

                var parts = firstLine.Split(' ');
                var method = parts.Length > 0 ? parts[0] : "GET";
                var path = parts.Length > 1 ? parts[1] : "/";

                string body = "";
                if (contentLength > 0)
                {
                    var buffer = new char[contentLength];
                    int read = await reader.ReadAsync(buffer, 0, contentLength);
                    body = new string(buffer, 0, read);
                }

                if (path == "/sse" && method == "GET")
                {
                    await HandleSseConnectionAsync(stream);
                    return;
                }

                if (path.StartsWith("/messages") && method == "POST")
                {
                    await HandleSseMessageAsync(stream, body);
                    return;
                }

                if (path == "/health" && method == "GET")
                {
                    await SendHttpResponseAsync(stream, 200, new { status = "healthy", server = _serverInfo });
                    return;
                }

                if (path == "/tools" && method == "GET")
                {
                    var tools = _tools.Values.Select(t => t["definition"]).ToList();
                    await SendHttpResponseAsync(stream, 200, new { tools });
                    return;
                }

                await SendHttpResponseAsync(stream, 404, new { error = "Not found" });
            }
        }

        private async Task HandleSseConnectionAsync(NetworkStream stream)
        {
            var sessionId = "sess_" + Guid.NewGuid().ToString("N");
            
            var headers = "HTTP/1.1 200 OK\r\n";
            headers += "Content-Type: text/event-stream\r\n";
            headers += "Cache-Control: no-cache\r\n";
            headers += "Connection: keep-alive\r\n";
            headers += $"X-Session-Id: {sessionId}\r\n\r\n";

            var bytes = Encoding.UTF8.GetBytes(headers);
            await stream.WriteAsync(bytes, 0, bytes.Length);

            _sessions[sessionId] = new Dictionary<string, object>
            {
                { "stream", stream },
                { "created_at", DateTimeOffset.UtcNow.ToUnixTimeSeconds() }
            };

            await SendSseEventAsync(stream, "endpoint", $"/messages?session_id={sessionId}");
            
            // Keep connection alive
            try
            {
                while (true)
                {
                    await Task.Delay(5000);
                    // Minimal ping could go here to detect disconnects
                }
            }
            catch
            {
                _sessions.Remove(sessionId);
            }
        }

        private async Task HandleSseMessageAsync(NetworkStream stream, string body)
        {
            try
            {
                var data = JsonSerializer.Deserialize<Dictionary<string, object>>(body);
                if (data == null)
                {
                    await SendHttpResponseAsync(stream, 400, new { error = "Invalid JSON" });
                    return;
                }

                var response = await HandleRequestAsync(data);
                await SendHttpResponseAsync(stream, 200, response);
            }
            catch
            {
                await SendHttpResponseAsync(stream, 400, new { error = "Invalid JSON" });
            }
        }

        private async Task SendSseEventAsync(NetworkStream stream, string @event, string data)
        {
            var msg = $"event: {@event}\ndata: {data}\n\n";
            var bytes = Encoding.UTF8.GetBytes(msg);
            await stream.WriteAsync(bytes, 0, bytes.Length);
            await stream.FlushAsync();
        }

        // =========================================================
        // CORE JSON-RPC HANDLER
        // =========================================================
        private async Task<object> HandleRequestAsync(Dictionary<string, object> request)
        {
            var method = request.TryGetValue("method", out var m) ? m.ToString() : null;
            var paramsObj = request.TryGetValue("params", out var p) && p is JsonElement je && je.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<Dictionary<string, object>>(je.GetRawText()) ?? new Dictionary<string, object>()
                : new Dictionary<string, object>();
            
            int? id = request.TryGetValue("id", out var i) && i is JsonElement ie && ie.ValueKind == JsonValueKind.Number ? ie.GetInt32() : null;

            Log("debug", $"Handling method: {method}", new { id });

            try
            {
                return method switch
                {
                    "initialize" => HandleInitialize(id, paramsObj),
                    "initialized" => HandleInitialized(id, paramsObj),
                    "tools/list" => HandleToolsList(id),
                    "tools/call" => await HandleToolsCallAsync(id, paramsObj),
                    "resources/list" => HandleResourcesList(id),
                    "resources/read" => await HandleResourcesReadAsync(id, paramsObj),
                    "resources/templates/list" => HandleResourceTemplatesList(id),
                    "prompts/list" => HandlePromptsList(id),
                    "prompts/get" => HandlePromptsGet(id, paramsObj),
                    "logging/setLevel" => HandleSetLogLevel(id, paramsObj),
                    "ping" => HandlePing(id),
                    _ => CreateError(id, -32601, $"Method not found: {method}")
                };
            }
            catch (Exception e)
            {
                Log("error", $"Exception in {method}: {e.Message}");
                return CreateError(id, -32603, e.Message);
            }
        }

        private void HandleNotification(Dictionary<string, object> request)
        {
            var method = request.TryGetValue("method", out var m) ? m.ToString() : null;
            var paramsObj = request.TryGetValue("params", out var p) ? p : new Dictionary<string, object>();

            switch (method)
            {
                case "notifications/initialized":
                    Log("debug", "Client initialized");
                    break;
                case "notifications/cancelled":
                    HandleCancelled(paramsObj as Dictionary<string, object> ?? new Dictionary<string, object>());
                    break;
                case "notifications/progress":
                    Log("debug", "Progress update", paramsObj);
                    break;
                default:
                    Log("warning", $"Unknown notification: {method}");
                    break;
            }
        }

        // =========================================================
        // LIFECYCLE METHODS
        // =========================================================
        private object HandleInitialize(int? id, Dictionary<string, object> parameters)
        {
            var clientInfo = parameters.TryGetValue("clientInfo", out var c) ? c : new { name = "unknown", version = "0.0.0" };
            
            Log("info", "Client initializing", new
            {
                client = clientInfo,
                protocolVersion = parameters.TryGetValue("protocolVersion", out var pv) ? pv : "unknown"
            });

            return CreateSuccess(id, new
            {
                protocolVersion = _protocolVersion,
                capabilities = _capabilities,
                serverInfo = _serverInfo,
                instructions = "This .NET MCP Server provides database tools, file system access, code analysis, and ASP.NET Core specific operations."
            });
        }

        private object HandleInitialized(int? id, Dictionary<string, object> parameters)
        {
            Log("info", "Client confirmed initialization");
            return CreateSuccess(id, new { });
        }

        private object HandlePing(int? id)
        {
            return CreateSuccess(id, new { });
        }

        // =========================================================
        // TOOLS METHODS
        // =========================================================
        private object HandleToolsList(int? id)
        {
            var tools = _tools.Values.Select(t => t["definition"]).ToList();
            return CreateSuccess(id, new
            {
                tools = tools,
                nextCursor = (string?)null
            });
        }

        private async Task<object> HandleToolsCallAsync(int? id, Dictionary<string, object> parameters)
        {
            var toolName = parameters.TryGetValue("name", out var n) ? n.ToString() : "";
            var argsDict = parameters.TryGetValue("arguments", out var a) && a is JsonElement je && je.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<Dictionary<string, object>>(je.GetRawText()) ?? new Dictionary<string, object>()
                : new Dictionary<string, object>();
            
            var meta = parameters.TryGetValue("_meta", out var m) ? m : new Dictionary<string, object>();

            Log("info", $"Executing tool: {toolName}", new { args = argsDict });

            if (string.IsNullOrEmpty(toolName) || !_tools.ContainsKey(toolName))
            {
                return CreateError(id, -32602, $"Unknown tool: {toolName}");
            }

            var tool = _tools[toolName];
            var handler = (Func<Dictionary<string, object>, Task<object>>)tool["handler"];

            try
            {
                var result = await handler(argsDict);
                var content = new List<object>
                {
                    new
                    {
                        type = "text",
                        text = result is string s ? s : JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true })
                    }
                };

                return CreateSuccess(id, new
                {
                    content = content,
                    isError = false,
                    _meta = meta
                });
            }
            catch (Exception e)
            {
                Log("error", $"Tool execution failed: {toolName}", new { error = e.Message });
                return CreateSuccess(id, new
                {
                    content = new List<object> { new { type = "text", text = "Error: " + e.Message } },
                    isError = true
                });
            }
        }

        // =========================================================
        // RESOURCES METHODS
        // =========================================================
        private object HandleResourcesList(int? id)
        {
            return CreateSuccess(id, new { resources = _resources.Values.ToList(), nextCursor = (string?)null });
        }

        private async Task<object> HandleResourcesReadAsync(int? id, Dictionary<string, object> parameters)
        {
            var uri = parameters.TryGetValue("uri", out var u) ? u.ToString() : "";
            Log("info", $"Reading resource: {uri}");

            if (uri == null || !uri.StartsWith("dotnet://"))
            {
                return CreateError(id, -32602, "Invalid URI scheme. Expected dotnet://");
            }

            var path = uri.Substring("dotnet://".Length);
            var parts = path.Split('/');
            var type = parts.Length > 0 ? parts[0] : "";
            var identifier = parts.Length > 1 ? parts[1] : "";

            try
            {
                object content = type switch
                {
                    "tables" => await GetTableListResourceAsync(),
                    "schema" => await GetSchemaResourceAsync(identifier),
                    "routes" => GetRoutesResource(),
                    "config" => GetConfigResource(identifier),
                    "env" => GetEnvResource(identifier),
                    _ => throw new Exception($"Unknown resource type: {type}")
                };

                return CreateSuccess(id, new
                {
                    contents = new List<object>
                    {
                        new
                        {
                            uri = uri,
                            mimeType = "application/json",
                            text = JsonSerializer.Serialize(content, new JsonSerializerOptions { WriteIndented = true })
                        }
                    }
                });
            }
            catch (Exception e)
            {
                return CreateError(id, -32603, e.Message);
            }
        }

        private object HandleResourceTemplatesList(int? id)
        {
            return CreateSuccess(id, new
            {
                resourceTemplates = new List<object>
                {
                    new
                    {
                        uriTemplate = "dotnet://tables/{table_name}",
                        name = "Table Schema",
                        mimeType = "application/json",
                        description = "Get schema for a specific database table"
                    },
                    new
                    {
                        uriTemplate = "dotnet://config/{key}",
                        name = "Config Value",
                        mimeType = "text/plain",
                        description = "Get an appsettings.json config value"
                    }
                }
            });
        }

        // =========================================================
        // PROMPTS METHODS
        // =========================================================
        private object HandlePromptsList(int? id)
        {
            var promptsList = _prompts.Values.Select(p => new
            {
                name = p["name"],
                description = p["description"],
                arguments = p.ContainsKey("arguments") ? p["arguments"] : new List<object>()
            }).ToList();

            return CreateSuccess(id, new { prompts = promptsList });
        }

        private object HandlePromptsGet(int? id, Dictionary<string, object> parameters)
        {
            var promptName = parameters.TryGetValue("name", out var n) ? n.ToString() : "";
            var argsDict = parameters.TryGetValue("arguments", out var a) && a is JsonElement je && je.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<Dictionary<string, object>>(je.GetRawText()) ?? new Dictionary<string, object>()
                : new Dictionary<string, object>();

            if (string.IsNullOrEmpty(promptName) || !_prompts.ContainsKey(promptName))
            {
                return CreateError(id, -32602, $"Unknown prompt: {promptName}");
            }

            var prompt = _prompts[promptName];
            var handler = (Func<Dictionary<string, object>, List<object>>)prompt["handler"];

            try
            {
                var messages = handler(argsDict);
                return CreateSuccess(id, new
                {
                    description = prompt["description"],
                    messages = messages
                });
            }
            catch (Exception e)
            {
                return CreateError(id, -32603, e.Message);
            }
        }

        private object HandleSetLogLevel(int? id, Dictionary<string, object> parameters)
        {
            var level = parameters.TryGetValue("level", out var l) ? l.ToString() : "info";
            Log("info", $"Log level set to: {level}");
            return CreateSuccess(id, new { });
        }

        private void HandleCancelled(Dictionary<string, object> parameters)
        {
            var requestId = parameters.TryGetValue("requestId", out var r) ? r : null;
            var reason = parameters.TryGetValue("reason", out var rea) ? rea : "Unknown";
            Log("info", $"Request {requestId} cancelled: {reason}");
        }

        // =========================================================
        // REGISTRATION
        // =========================================================
        private void RegisterPrimitives()
        {
            RegisterTools();
            RegisterResources();
            RegisterPrompts();
        }

        private SqlConnection GetConnection()
        {
            return new SqlConnection(_configuration.GetConnectionString("DefaultConnection"));
        }

        private void RegisterTools()
        {
            _tools["list_tables"] = new Dictionary<string, object>
            {
                {
                    "definition", new
                    {
                        name = "list_tables",
                        description = "List all tables in the database with record counts",
                        inputSchema = new { type = "object", properties = new { }, required = new string[] { } }
                    }
                },
                {
                    "handler", new Func<Dictionary<string, object>, Task<object>>(async (args) =>
                    {
                        var result = new List<object>();
                        using var conn = GetConnection();
                        await conn.OpenAsync();
                        using var cmd = new SqlCommand("SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_TYPE = 'BASE TABLE'", conn);
                        using var reader = await cmd.ExecuteReaderAsync();
                        var tables = new List<string>();
                        while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
                        reader.Close();

                        foreach (var table in tables)
                        {
                            using var countCmd = new SqlCommand($"SELECT COUNT(*) FROM [{table}]", conn);
                            var count = (int)await countCmd.ExecuteScalarAsync()!;
                            result.Add(new { name = table, records = count });
                        }
                        return new { tables = result, total = result.Count };
                    })
                }
            };

            _tools["query_table"] = new Dictionary<string, object>
            {
                {
                    "definition", new
                    {
                        name = "query_table",
                        description = "Query records from a database table",
                        inputSchema = new
                        {
                            type = "object",
                            properties = new Dictionary<string, object>
                            {
                                { "table", new { type = "string", description = "Name of the table to query" } },
                                { "limit", new { type = "integer", description = "Max records to return", @default = 50 } },
                                { "offset", new { type = "integer", description = "Records to skip", @default = 0 } }
                            },
                            required = new[] { "table" }
                        }
                    }
                },
                {
                    "handler", new Func<Dictionary<string, object>, Task<object>>(async (args) =>
                    {
                        var table = args.TryGetValue("table", out var t) && t is JsonElement te ? te.GetString() : null;
                        if (string.IsNullOrEmpty(table)) throw new Exception("Table name required.");
                        
                        var limit = args.TryGetValue("limit", out var l) && l is JsonElement le ? Math.Min(le.GetInt32(), 100) : 50;
                        var offset = args.TryGetValue("offset", out var o) && o is JsonElement oe ? oe.GetInt32() : 0;

                        using var conn = GetConnection();
                        await conn.OpenAsync();

                        var sql = $"SELECT * FROM [{table}] ORDER BY (SELECT NULL) OFFSET {offset} ROWS FETCH NEXT {limit} ROWS ONLY";
                        using var cmd = new SqlCommand(sql, conn);
                        using var reader = await cmd.ExecuteReaderAsync();
                        var records = new List<Dictionary<string, object>>();

                        while (await reader.ReadAsync())
                        {
                            var row = new Dictionary<string, object>();
                            for (int i = 0; i < reader.FieldCount; i++) row[reader.GetName(i)] = reader.IsDBNull(i) ? null! : reader.GetValue(i);
                            records.Add(row);
                        }
                        
                        reader.Close();
                        using var countCmd = new SqlCommand($"SELECT COUNT(*) FROM [{table}]", conn);
                        var total = (int)await countCmd.ExecuteScalarAsync()!;

                        return new { table = table, records = records, count = records.Count, total = total, limit = limit, offset = offset };
                    })
                }
            };

            _tools["get_schema"] = new Dictionary<string, object>
            {
                {
                    "definition", new
                    {
                        name = "get_schema",
                        description = "Get detailed column information for a database table",
                        inputSchema = new
                        {
                            type = "object",
                            properties = new { table = new { type = "string" } },
                            required = new[] { "table" }
                        }
                    }
                },
                {
                    "handler", new Func<Dictionary<string, object>, Task<object>>(async (args) =>
                    {
                        var table = args.TryGetValue("table", out var t) && t is JsonElement te ? te.GetString() : null;
                        if (string.IsNullOrEmpty(table)) throw new Exception("Table name required.");

                        using var conn = GetConnection();
                        await conn.OpenAsync();
                        using var cmd = new SqlCommand("SELECT COLUMN_NAME, DATA_TYPE, IS_NULLABLE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = @t", conn);
                        cmd.Parameters.AddWithValue("@t", table);
                        using var reader = await cmd.ExecuteReaderAsync();
                        var columns = new List<object>();

                        while (await reader.ReadAsync())
                        {
                            columns.Add(new { name = reader.GetString(0), type = reader.GetString(1), nullable = reader.GetString(2) == "YES" });
                        }

                        return new { table = table, columns = columns, column_count = columns.Count };
                    })
                }
            };

            _tools["execute_query"] = new Dictionary<string, object>
            {
                {
                    "definition", new
                    {
                        name = "execute_query",
                        description = "Execute a raw SELECT query",
                        inputSchema = new
                        {
                            type = "object",
                            properties = new { query = new { type = "string" } },
                            required = new[] { "query" }
                        }
                    }
                },
                {
                    "handler", new Func<Dictionary<string, object>, Task<object>>(async (args) =>
                    {
                        var query = args.TryGetValue("query", out var q) && q is JsonElement qe ? qe.GetString() : null;
                        if (string.IsNullOrEmpty(query)) throw new Exception("query is required.");
                        if (!query.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)) throw new Exception("Only SELECT allowed.");

                        using var conn = GetConnection();
                        await conn.OpenAsync();
                        using var cmd = new SqlCommand(query, conn);
                        using var reader = await cmd.ExecuteReaderAsync();
                        var records = new List<Dictionary<string, object>>();

                        while (await reader.ReadAsync())
                        {
                            var row = new Dictionary<string, object>();
                            for (int i = 0; i < reader.FieldCount; i++) row[reader.GetName(i)] = reader.IsDBNull(i) ? null! : reader.GetValue(i);
                            records.Add(row);
                        }

                        return new { query = query, results = records, count = records.Count };
                    })
                }
            };

            _tools["dotnet"] = new Dictionary<string, object>
            {
                {
                    "definition", new
                    {
                        name = "dotnet",
                        description = "Run a dotnet command",
                        inputSchema = new
                        {
                            type = "object",
                            properties = new { command = new { type = "string" }, args = new { type = "array", items = new { type = "string" } } },
                            required = new[] { "command" }
                        }
                    }
                },
                {
                    "handler", new Func<Dictionary<string, object>, Task<object>>(async (args) =>
                    {
                        var cmd = args.TryGetValue("command", out var c) && c is JsonElement ce ? ce.GetString() : "build";
                        return await Task.FromResult(new { command = cmd, output = "Command execution placeholder for safety.", exit_code = 0 });
                    })
                }
            };

            _tools["get_routes"] = new Dictionary<string, object>
            {
                {
                    "definition", new
                    {
                        name = "get_routes",
                        description = "List all registered routes",
                        inputSchema = new { type = "object", properties = new { }, required = new string[] { } }
                    }
                },
                {
                    "handler", new Func<Dictionary<string, object>, Task<object>>(async (args) =>
                    {
                        var endpoints = _endpointDataSource.Endpoints.OfType<RouteEndpoint>().ToList();
                        var routes = endpoints.Select(e => new
                        {
                            methods = e.Metadata.OfType<HttpMethodMetadata>().FirstOrDefault()?.HttpMethods ?? new[] { "ANY" },
                            uri = e.RoutePattern.RawText,
                            name = e.Metadata.OfType<EndpointNameMetadata>().FirstOrDefault()?.EndpointName
                        }).ToList();

                        return await Task.FromResult(new { routes = routes, total = routes.Count });
                    })
                }
            };

            _tools["read_file"] = new Dictionary<string, object>
            {
                {
                    "definition", new
                    {
                        name = "read_file",
                        description = "Read file contents",
                        inputSchema = new
                        {
                            type = "object",
                            properties = new { path = new { type = "string" } },
                            required = new[] { "path" }
                        }
                    }
                },
                {
                    "handler", new Func<Dictionary<string, object>, Task<object>>(async (args) =>
                    {
                        var path = args.TryGetValue("path", out var p) && p is JsonElement pe ? pe.GetString() : "";
                        var basePath = _env.ContentRootPath;
                        var fullPath = Path.GetFullPath(Path.Combine(basePath, path!));
                        if (!fullPath.StartsWith(basePath)) throw new Exception("Invalid path.");
                        if (!File.Exists(fullPath) && !Directory.Exists(fullPath)) throw new Exception("Not found.");

                        if (Directory.Exists(fullPath))
                        {
                            var files = Directory.GetFileSystemEntries(fullPath).Select(Path.GetFileName).ToList();
                            return await Task.FromResult(new { path = path, type = "directory", contents = files });
                        }

                        var content = await File.ReadAllTextAsync(fullPath);
                        return new { path = path, type = "file", size = content.Length, content = content };
                    })
                }
            };

            _tools["search_code"] = new Dictionary<string, object>
            {
                {
                    "definition", new
                    {
                        name = "search_code",
                        description = "Search for text patterns across .cs files",
                        inputSchema = new
                        {
                            type = "object",
                            properties = new { query = new { type = "string" }, path = new { type = "string", @default = "" } },
                            required = new[] { "query" }
                        }
                    }
                },
                {
                    "handler", new Func<Dictionary<string, object>, Task<object>>(async (args) =>
                    {
                        var query = args.TryGetValue("query", out var q) && q is JsonElement qe ? qe.GetString() : "";
                        var subPath = args.TryGetValue("path", out var p) && p is JsonElement pe ? pe.GetString() : "";
                        var searchPath = Path.GetFullPath(Path.Combine(_env.ContentRootPath, subPath!));
                        
                        var results = new List<object>();
                        foreach (var file in Directory.EnumerateFiles(searchPath, "*.cs", SearchOption.AllDirectories))
                        {
                            var lines = await File.ReadAllLinesAsync(file);
                            for (int i = 0; i < lines.Length; i++)
                            {
                                if (lines[i].Contains(query!))
                                {
                                    results.Add(new { file = Path.GetRelativePath(_env.ContentRootPath, file), line = i + 1 });
                                }
                            }
                        }
                        return new { query = query, matches = results, total = results.Count };
                    })
                }
            };
            
            _tools["env_info"] = new Dictionary<string, object>
            {
                {
                    "definition", new
                    {
                        name = "env_info",
                        description = "Get ASP.NET Core environment info",
                        inputSchema = new { type = "object", properties = new { }, required = new string[] { } }
                    }
                },
                {
                    "handler", new Func<Dictionary<string, object>, Task<object>>(async (args) =>
                    {
                        return await Task.FromResult(new
                        {
                            environment = _env.EnvironmentName,
                            version = Environment.Version.ToString(),
                            os = Environment.OSVersion.ToString(),
                            database = _configuration.GetConnectionString("DefaultConnection") != null ? "Configured" : "Not Configured"
                        });
                    })
                }
            };
        }

        private void RegisterResources()
        {
            _resources["dotnet://tables"] = new Dictionary<string, object>
            {
                { "uri", "dotnet://tables" },
                { "name", "Database Tables" },
                { "mimeType", "application/json" },
                { "description", "List of all database tables" }
            };

            _resources["dotnet://routes"] = new Dictionary<string, object>
            {
                { "uri", "dotnet://routes" },
                { "name", "Application Routes" },
                { "mimeType", "application/json" },
                { "description", "All registered application routes" }
            };
        }

        private void RegisterPrompts()
        {
            _prompts["generate_migration"] = new Dictionary<string, object>
            {
                { "name", "generate_migration" },
                { "description", "Generate EF Core migration based on requirements" },
                {
                    "arguments", new List<object>
                    {
                        new { name = "table_name", description = "Name of the table to create", required = true },
                        new { name = "columns", description = "Column definitions", required = true }
                    }
                },
                {
                    "handler", new Func<Dictionary<string, object>, List<object>>(args =>
                    {
                        var table = args.TryGetValue("table_name", out var t) && t is JsonElement te ? te.GetString() : "";
                        var columns = args.TryGetValue("columns", out var c) && c is JsonElement ce ? ce.GetString() : "";
                        return new List<object>
                        {
                            new { role = "user", content = new { type = "text", text = $"Generate an EF Core entity and migration for table '{table}' with columns: {columns}." } }
                        };
                    })
                }
            };

            _prompts["debug_error"] = new Dictionary<string, object>
            {
                { "name", "debug_error" },
                { "description", "Debug a .NET error" },
                {
                    "arguments", new List<object>
                    {
                        new { name = "error_message", description = "Error message", required = true },
                        new { name = "file", description = "File where error occurred", required = false }
                    }
                },
                {
                    "handler", new Func<Dictionary<string, object>, List<object>>(args =>
                    {
                        var error = args.TryGetValue("error_message", out var e) && e is JsonElement ee ? ee.GetString() : "";
                        var file = args.TryGetValue("file", out var f) && f is JsonElement fe ? fe.GetString() : "unknown";
                        return new List<object>
                        {
                            new { role = "system", content = "You are a .NET debugging expert." },
                            new { role = "user", content = new { type = "text", text = $"Debug this error:\n\nError: {error}\nFile: {file}\n\nProvide: 1) Root cause 2) Fix 3) Prevention" } }
                        };
                    })
                }
            };

            _prompts["code_review"] = new Dictionary<string, object>
            {
                { "name", "code_review" },
                { "description", "Review C# code for best practices" },
                {
                    "arguments", new List<object>
                    {
                        new { name = "code", description = "The code to review", required = true }
                    }
                },
                {
                    "handler", new Func<Dictionary<string, object>, List<object>>(args =>
                    {
                        var code = args.TryGetValue("code", out var c) && c is JsonElement ce ? ce.GetString() : "";
                        return new List<object>
                        {
                            new { role = "user", content = new { type = "text", text = $"Review this C# code for:\n1. Security issues\n2. Performance\n3. Best practices\n4. Code style\n\n```csharp\n{code}\n```" } }
                        };
                    })
                }
            };
        }

        private async Task<object> GetTableListResourceAsync()
        {
            using var conn = GetConnection();
            await conn.OpenAsync();
            using var cmd = new SqlCommand("SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_TYPE = 'BASE TABLE'", conn);
            using var reader = await cmd.ExecuteReaderAsync();
            var tables = new List<string>();
            while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
            return new { tables = tables, count = tables.Count, timestamp = DateTime.UtcNow.ToString("O") };
        }

        private async Task<object> GetSchemaResourceAsync(string table)
        {
            using var conn = GetConnection();
            await conn.OpenAsync();
            using var cmd = new SqlCommand("SELECT COLUMN_NAME, DATA_TYPE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = @t", conn);
            cmd.Parameters.AddWithValue("@t", table);
            using var reader = await cmd.ExecuteReaderAsync();
            var columns = new List<object>();
            while (await reader.ReadAsync()) columns.Add(new { name = reader.GetString(0), type = reader.GetString(1) });
            return new { table = table, columns = columns };
        }

        private object GetRoutesResource()
        {
            var endpoints = _endpointDataSource.Endpoints.OfType<RouteEndpoint>().ToList();
            var routes = endpoints.Select(e => new
            {
                methods = e.Metadata.OfType<HttpMethodMetadata>().FirstOrDefault()?.HttpMethods ?? new[] { "ANY" },
                uri = e.RoutePattern.RawText,
                name = e.Metadata.OfType<EndpointNameMetadata>().FirstOrDefault()?.EndpointName
            }).ToList();
            return new { routes = routes, count = routes.Count };
        }

        private object GetConfigResource(string key)
        {
            return new { key = key, value = _configuration[key] };
        }

        private object GetEnvResource(string key)
        {
            return new { key = key, value = Environment.GetEnvironmentVariable(key) };
        }

        // =========================================================
        // HELPERS
        // =========================================================
        private object CreateSuccess(int? id, object result)
        {
            return new { jsonrpc = "2.0", id = id, result = result };
        }

        private object CreateError(int? id, int code, string message, object? data = null)
        {
            var error = new Dictionary<string, object> { { "code", code }, { "message", message } };
            if (data != null) error["data"] = data;
            return new { jsonrpc = "2.0", id = id, error = error };
        }

        private void SendResponse(object response)
        {
            var json = JsonSerializer.Serialize(response);
            Console.WriteLine(json);
        }

        private void SendError(int? id, int code, string message)
        {
            SendResponse(CreateError(id, code, message));
        }

        private async Task SendHttpResponseAsync(NetworkStream stream, int status, object data)
        {
            var body = JsonSerializer.Serialize(data);
            var headers = $"HTTP/1.1 {status}\r\n" +
                          "Content-Type: application/json\r\n" +
                          $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n" +
                          "Access-Control-Allow-Origin: *\r\n" +
                          "Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n" +
                          "Access-Control-Allow-Headers: Content-Type\r\n\r\n";

            var headerBytes = Encoding.UTF8.GetBytes(headers);
            var bodyBytes = Encoding.UTF8.GetBytes(body);
            
            await stream.WriteAsync(headerBytes, 0, headerBytes.Length);
            await stream.WriteAsync(bodyBytes, 0, bodyBytes.Length);
        }

        private void Log(string level, string message, object? extra = null)
        {
            var entry = new Dictionary<string, object>
            {
                { "level", level },
                { "message", message },
                { "timestamp", DateTime.UtcNow.ToString("O") }
            };

            if (_currentRequestId != null) entry["request_id"] = _currentRequestId;
            if (extra != null) entry["extra"] = extra;

            SendLoggingNotification(level, message);
            _logger.LogInformation($"[MCP] {message} {JsonSerializer.Serialize(extra)}");
        }

        private void SendLoggingNotification(string level, string message)
        {
            var notification = new
            {
                jsonrpc = "2.0",
                method = "notifications/message",
                @params = new { level = level, data = message }
            };
            SendResponse(notification);
        }
    }
}
