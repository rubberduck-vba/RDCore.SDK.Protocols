using RDCore.SDK.Assistant;
using RDCore.SDK.Client;
using RDCore.SDK.Platform.Protocol;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace RDCore.Tests.Assistant;

/// <summary>
/// The arguments and results of the tools that run the workspace's code, as an assistant writes and reads them: the platform's JSON, which refuses a
/// member a record does not have, as the tools read their arguments.
/// </summary>
[TestClass]
public sealed class RunToolsJsonTests
{
    private static readonly JsonSerializerOptions Options = new(RDCorePlatformJson.Options) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    // a model that names only the procedure starts a session that stops at errors, not at entry, with no breakpoints.
    [TestMethod]
    public void ADebugStartThatNamesOnlyTheProcedure_StopsAtErrorsAndNowhereElse()
    {
        var read = JsonSerializer.Deserialize<DebugStartToolArguments>("""{"procedure":"Module1.Divide"}""", Options)!;

        Assert.AreEqual(("Module1.Divide", true, false), (read.Procedure, read.BreakOnErrors, read.StopOnEntry));
        Assert.IsEmpty(read.Breakpoints);
        Assert.IsNull(read.TimeLimitSeconds);
    }

    // the model reads how a run ended, and how it steps, by name.
    [TestMethod]
    public void OutcomesStopReasonsAndStepActions_AreWrittenByName()
    {
        var snapshot = new DebugSnapshotToolResult
        {
            Session = "d1",
            State = DebugSessionState.Ended,
            Result = new RunToolResult { Outcome = RunToolOutcome.RuntimeError },
        };
        var stopped = new ToolDebugStop { Reason = DebugStopReason.TimeLimit, Frame = new ToolStackFrame { Module = "Module1", Procedure = "Spin" } };

        var json = JsonNode.Parse(JsonSerializer.Serialize(snapshot, Options))!;
        var step = JsonSerializer.Deserialize<DebugStepToolArguments>("""{"session":"d1","action":"StepOver"}""", Options)!;

        Assert.AreEqual(("Ended", "RuntimeError"), ((string?)json["state"], (string?)json["result"]!["outcome"]));
        Assert.AreEqual("TimeLimit", (string?)JsonNode.Parse(JsonSerializer.Serialize(stopped, Options))!["reason"]);
        Assert.AreEqual(DebugStepAction.StepOver, step.Action);
    }

    [TestMethod]
    public void ARunsResult_IsWrittenAndReadBack()
    {
        var result = new RunToolResult
        {
            Outcome = RunToolOutcome.RuntimeError,
            ByRef = new Dictionary<string, RunValue> { ["total"] = new("Double", "7.5") },
            Output = ["a", "b"],
            TotalLines = 2,
            Dialogs = [new ToolDialog { Kind = "MsgBox", Prompt = "Go on?", Buttons = ["vbYes", "vbNo"], Answered = true, Answer = "vbYes" }],
            Error = new ToolRunError
            {
                Number = 11,
                Code = "VBR00011",
                Description = "Division by zero",
                Stack = [new ToolStackFrame { Module = "Module1", Procedure = "Divide", Location = new TextLocation("Calc.bas", new(new(4, 5), new(4, 10))) }],
            },
            RefusedCalls = [new ToolRefusedCall { Call = "CreateObject(\"Excel.Application\")", Reason = "automation is disabled" }],
            RunningMs = 12,
            Attended = true,
        };

        var read = JsonSerializer.Deserialize<RunToolResult>(JsonSerializer.Serialize(result, Options), Options)!;

        Assert.AreEqual(result.ByRef["total"], read.ByRef["total"]);
        CollectionAssert.AreEqual(new[] { "vbYes", "vbNo" }, read.Dialogs.Single().Buttons.ToArray());
        Assert.AreEqual("vbYes", read.Dialogs.Single().Answer);
        Assert.AreEqual(result.Error.Stack.Single(), read.Error!.Stack.Single());
        Assert.AreEqual(result.RefusedCalls.Single(), read.RefusedCalls.Single());
        Assert.AreEqual((12L, true), (read.RunningMs, read.Attended));
    }
}
