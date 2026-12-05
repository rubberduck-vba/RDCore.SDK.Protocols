using RDCore.SDK.Assistant;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;

namespace RDCore.Tests.Assistant;

/// <summary>
/// A call of a tool that runs code is put to the person first, through the host (<c>elicitation/create</c>), when the host can ask: these sessions run a
/// <see cref="McpToolServer"/> over a pair of pipes, as a host runs one over a process's standard input and output.
/// </summary>
[TestClass]
public sealed class McpRunApprovalTests
{
    private const string RunTool = "run_procedure";
    private const string ReadTool = "references";

    private static readonly ToolsListResult Catalog = new()
    {
        Tools =
        [
            new ToolDescriptor { Name = RunTool, Annotations = new ToolAnnotations { DestructiveHint = true, RunsCodeHint = true } },
            new ToolDescriptor { Name = ReadTool, Annotations = new ToolAnnotations { ReadOnlyHint = true } },
        ],
    };

    private static readonly string Eliciting = Initialize("""{"elicitation":{}}""");

    private static readonly string NotEliciting = Initialize("{}");

    private static string Initialize(string capabilities)
        => new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "initialize",
            ["params"] = new JsonObject { ["protocolVersion"] = "2025-06-18", ["capabilities"] = JsonNode.Parse(capabilities) },
        }.ToJsonString();

    private static string Call(int id, string tool)
        => new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = new JsonObject { ["procedure"] = "Module1.Add" } },
        }.ToJsonString();

    private static string Answer(JsonNode? id, string result) => $$"""{"jsonrpc":"2.0","id":{{id!.ToJsonString()}},"result":{{result}}}""";

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ARunThePersonDeclines_IsRefused_AndNeverReachesTheSource()
    {
        var tools = new Tools();
        await using var session = await Session.StartAsync(tools, Eliciting);

        await session.SendAsync(Call(2, RunTool));
        var asked = await session.AskedAsync();
        await session.SendAsync(Answer(asked["id"], """{"action":"decline"}"""));
        var answer = await session.NextAsync();

        StringAssert.Contains((string?)asked["params"]!["message"], "Module1.Add");
        Assert.AreEqual(2, (int)answer["id"]!);
        Assert.IsTrue((bool)answer["result"]!["isError"]!);
        Assert.IsEmpty(tools.Calls);
    }

    // "allow for this session" holds for every later run of the session: none is put to the person again.
    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ARunAllowedForTheSession_RunsAndIsNotAskedAgain()
    {
        var tools = new Tools();
        await using var session = await Session.StartAsync(tools, Eliciting);

        await session.SendAsync(Call(2, RunTool));
        var asked = await session.AskedAsync();
        await session.SendAsync(Answer(asked["id"], """{"action":"accept","content":{"allowForSession":true}}"""));
        var first = await session.NextAsync();
        await session.SendAsync(Call(3, RunTool));
        var second = await session.NextAsync();

        Assert.AreEqual((2, "ran"), ((int)first["id"]!, (string?)first["result"]!["content"]![0]!["text"]));
        Assert.AreEqual((3, "ran"), ((int)second["id"]!, (string?)second["result"]!["content"]![0]!["text"]));
        Assert.HasCount(2, tools.Calls);
    }

    // a host that cannot ask the person, and a tool that runs no code, are not put to the person: the call goes through as it comes.
    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task OnlyARunToAHostThatAsks_IsPutToThePerson()
    {
        var readTools = new Tools();
        var runTools = new Tools();
        await using var eliciting = await Session.StartAsync(readTools, Eliciting);
        await using var notEliciting = await Session.StartAsync(runTools, NotEliciting);

        await eliciting.SendAsync(Call(2, ReadTool));
        var read = await eliciting.NextAsync();
        await notEliciting.SendAsync(Call(2, RunTool));
        var run = await notEliciting.NextAsync();

        Assert.AreEqual((2, "ran"), ((int)read["id"]!, (string?)read["result"]!["content"]![0]!["text"]));
        Assert.AreEqual((2, "ran"), ((int)run["id"]!, (string?)run["result"]!["content"]![0]!["text"]));
        Assert.HasCount(1, readTools.Calls);
        Assert.HasCount(1, runTools.Calls);
    }

    // a host that fails to ask has not had the run allowed: it is refused, naming what the host said.
    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ARunTheHostFailsToAskAbout_IsRefused()
    {
        var tools = new Tools();
        await using var session = await Session.StartAsync(tools, Eliciting);

        await session.SendAsync(Call(2, RunTool));
        var asked = await session.AskedAsync();
        await session.SendAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = asked["id"]!.DeepClone(),
            ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "no dialogs here" },
        }.ToJsonString());
        var answer = await session.NextAsync();

        Assert.IsTrue((bool)answer["result"]!["isError"]!);
        StringAssert.Contains((string?)answer["result"]!["content"]![0]!["text"], "no dialogs here");
        Assert.IsEmpty(tools.Calls);
    }

    private sealed class Tools : IAssistantToolSource
    {
        public List<ToolCallParams> Calls { get; } = [];

        public Task WaitForReadyAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<ToolsListResult> ListAsync(CancellationToken cancellationToken) => Task.FromResult(Catalog);

        public Task<ToolCallResult> CallAsync(ToolCallParams call, CancellationToken cancellationToken)
        {
            lock (Calls)
            {
                Calls.Add(call);
            }

            return Task.FromResult(ToolCallResult.Of("ran"));
        }
    }

    // a host on one end of two pipes, the server on the other, initialized.
    private sealed class Session : IAsyncDisposable
    {
        private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);
        private readonly AnonymousPipeServerStream _toServer = new(PipeDirection.Out);
        private readonly AnonymousPipeServerStream _fromServer = new(PipeDirection.In);
        private readonly AnonymousPipeClientStream _serverInput;
        private readonly AnonymousPipeClientStream _serverOutput;
        private readonly StreamReader _answers;
        private readonly Task _run;

        private Session(IAssistantToolSource tools)
        {
            _serverInput = new AnonymousPipeClientStream(PipeDirection.In, _toServer.ClientSafePipeHandle);
            _serverOutput = new AnonymousPipeClientStream(PipeDirection.Out, _fromServer.ClientSafePipeHandle);
            _answers = new StreamReader(_fromServer, new UTF8Encoding(false));
            var server = new McpToolServer(tools, new McpServerInfo { Name = "rdcore", Version = "1" });
            _run = Task.Run(async () =>
            {
                try
                {
                    await server.RunAsync(_serverInput, _serverOutput, CancellationToken.None);
                }
                finally
                {
                    _serverOutput.Dispose();
                }
            });
        }

        public static async Task<Session> StartAsync(IAssistantToolSource tools, string initialize)
        {
            var session = new Session(tools);
            await session.SendAsync(initialize);
            await session.NextAsync();
            return session;
        }

        public async Task SendAsync(string message)
        {
            await _toServer.WriteAsync(Encoding.UTF8.GetBytes(message + "\n"));
            await _toServer.FlushAsync();
        }

        public async Task<JsonObject> NextAsync()
            => JsonNode.Parse(await _answers.ReadLineAsync().WaitAsync(HangGuard) ?? throw new AssertFailedException("the server ended"))!.AsObject();

        // the next message, which must be the server putting the call to the person through the host.
        public async Task<JsonObject> AskedAsync()
        {
            var next = await NextAsync();
            Assert.AreEqual("elicitation/create", (string?)next["method"], next.ToJsonString());
            return next;
        }

        public async ValueTask DisposeAsync()
        {
            _toServer.Dispose();
            await _run.WaitAsync(HangGuard);
            _answers.Dispose();
            _serverInput.Dispose();
        }
    }
}
