using System.IO.Pipelines;
using System.Text.Json;
using Logistics.Application.AiAssistant;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Logistics.Infrastructure.AiAssistant.Mcp;

// Private streams are an actual JSON-RPC transport. No public listener, bearer token or model-supplied actor.
public sealed class LogisticsMcpSessionFactory : IAiToolSessionFactory
{
    public async Task<IAiToolSession> OpenAsync(Func<CancellationToken, Task> authorize,
        Func<string, JsonElement, CancellationToken, Task<JsonElement>> handler, CancellationToken ct)
    {
        await authorize(ct);
        var input = new Pipe();
        var output = new Pipe();
        var lifetime = new CancellationTokenSource();
        var server = McpServer.Create(new StreamServerTransport(input.Reader.AsStream(), output.Writer.AsStream()), new McpServerOptions
        {
            ServerInfo = new() { Name = "Logistics.Admin.Tools", Version = "1.0.0" },
            Capabilities = new() { Tools = new() },
            Handlers = new McpServerHandlers
            {
                ListToolsHandler = async (_, token) =>
                {
                    await authorize(token);
                    return new ListToolsResult { Tools = AiToolCatalog.Definitions.Select(d => new Tool
                        { Name = d.Name, Description = d.Description, InputSchema = d.Schema }).ToList() };
                },
                CallToolHandler = async (context, token) =>
                {
                    await authorize(token);
                    var parameters = context.Params ?? throw new InvalidOperationException();
                    var args = AiJson.Element(parameters.Arguments ?? new Dictionary<string, JsonElement>());
                    JsonElement result;
                    try
                    {
                        try { AiToolCatalog.Check(parameters.Name, args); }
                        catch (AiToolArgumentsException ex) { return Response(AiJson.Element(new { error = "InvalidArguments", argumentIssue = ex.Issue })); }
                        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
                        {
                            // Never return exception text or property names supplied by the caller.
                            return Response(AiJson.Element(new { error = "InvalidArguments", argumentIssue =
                                new Logistics.Contracts.AiAssistant.AiToolArgumentIssue("$", "Dùng đúng trường và kiểu đã mô tả trong schema của công cụ.", "Schema") }));
                        }
                        result = await handler(parameters.Name, args, token);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (AiToolArgumentsException ex)
                    { result = AiJson.Element(new { error = "InvalidArguments", argumentIssue = ex.Issue }); }
                    catch (Logistics.Application.Common.Exceptions.ValidationException ex)
                    { result = AiJson.Element(new { error = "Validation", fields = ex.Errors }); }
                    catch (Logistics.Application.Common.Exceptions.ForbiddenException)
                    { result = AiJson.Element(new { error = "Forbidden" }); }
                    catch (Logistics.Application.Common.Exceptions.NotFoundException)
                    { result = AiJson.Element(new { error = "NotFound" }); }
                    catch (Logistics.Application.Common.Exceptions.BadRequestException)
                    { result = AiJson.Element(new { error = "InvalidData", guidance = "Dữ kiện hoặc điều kiện hiện tại chưa phù hợp. Kiểm tra lại trước khi tiếp tục." }); }
                    catch (Logistics.Application.Common.Exceptions.ConflictException)
                    { result = AiJson.Element(new { error = "Conflict", guidance = "Tải lại hội thoại hoặc đề xuất." }); }
                    catch (Exception)
                    { result = AiJson.Element(new { error = "ToolFailed", guidance = "Chưa có kết quả; không báo thao tác thành công." }); }
                    return Response(result);
                }
            }
        });
        var running = server.RunAsync(lifetime.Token);
        try
        {
            var client = await McpClient.CreateAsync(new StreamClientTransport(input.Writer.AsStream(), output.Reader.AsStream()),
                cancellationToken: ct);
            return new Session(client, server, lifetime, running);
        }
        catch
        {
            lifetime.Cancel();
            await server.DisposeAsync();
            try { await running; } catch (OperationCanceledException) { }
            lifetime.Dispose();
            throw;
        }
    }

    private static CallToolResult Response(JsonElement value) => new()
    {
        IsError = value.TryGetProperty("error", out _),
        Content = [new TextContentBlock { Text = value.GetRawText() }]
    };

    private sealed class Session(McpClient client, McpServer server, CancellationTokenSource lifetime, Task running) : IAiToolSession
    {
        public async Task<IReadOnlyList<AiToolDefinition>> ListAsync(CancellationToken ct) =>
            (await client.ListToolsAsync(cancellationToken: ct)).Select(t =>
                new AiToolDefinition(t.Name, t.Description ?? "", t.JsonSchema)).ToArray();
        public async Task<JsonElement> CallAsync(string name, JsonElement arguments, CancellationToken ct)
        {
            var result = await client.CallToolAsync(name, arguments.Deserialize<Dictionary<string, object?>>(), cancellationToken: ct);
            var text = result.Content.OfType<TextContentBlock>().SingleOrDefault()?.Text;
            return text is null ? AiJson.Element(new { error = "InvalidMcpResult" }) : JsonDocument.Parse(text).RootElement.Clone();
        }
        public async ValueTask DisposeAsync()
        {
            await client.DisposeAsync();
            lifetime.Cancel();
            await server.DisposeAsync();
            try { await running; } catch (OperationCanceledException) { }
            lifetime.Dispose();
        }
    }
}
