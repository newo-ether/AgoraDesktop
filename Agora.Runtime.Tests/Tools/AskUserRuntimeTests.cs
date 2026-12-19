using System.Text.Json;
using Agora.Execution;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class AskUserRuntimeTests
{
    [Fact]
    public async Task BlockingSetValidatesAtomicallyAndRejectsStaleOrDuplicateAnswers()
    {
        var controller = new AskUserController();
        using var args = JsonDocument.Parse("{\"questions\":[{\"question\":\"pick\",\"options\":[\"one\",\"two\"]},{\"question\":\"explain\"}]}");
        var result = controller.AskAsync("c", args.RootElement, _ => throw new InvalidOperationException("blocking must not queue"), TestContext.Current.CancellationToken);
        var request = Assert.Single(controller.Requests);
        Assert.False(result.IsCompleted);
        await Assert.ThrowsAsync<ArgumentException>(() => controller.SubmitAsync(request.Id,
            [new UserAnswer(["invalid"], null, true), new UserAnswer([], "text", true)]));
        Assert.Single(controller.Requests);
        Assert.False(await controller.SubmitAsync("stale", []));
        Assert.True(await controller.SubmitAsync(request.Id, [new UserAnswer(["two"], null, true), new UserAnswer([], null, false)]));
        Assert.False(await controller.SubmitAsync(request.Id, [new UserAnswer(["one"], null, true), new UserAnswer([], null, false)]));
        var response = await result.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Contains("two", response.Content);
        Assert.Contains("false", response.Content);
        Assert.Empty(controller.Requests);
    }

    [Fact]
    public async Task TimeoutSkipsEveryQuestionAndRejectsLateAnswers()
    {
        var controller = new AskUserController();
        using var args = JsonDocument.Parse("""{"questions":[{"question":"first"},{"question":"second"}]}""");
        var result = controller.AskAsync("c", args.RootElement, _ => Task.CompletedTask,
            TestContext.Current.CancellationToken, TimeSpan.FromMilliseconds(100));
        var request = Assert.Single(controller.Requests);
        using var response = JsonDocument.Parse((await result).Content);
        var answers = response.RootElement.GetProperty("answers");
        Assert.Equal(2, answers.GetArrayLength());
        Assert.All(answers.EnumerateArray(), answer => Assert.False(answer.GetProperty("answered").GetBoolean()));
        Assert.Empty(controller.Requests);
        Assert.False(await controller.SubmitAsync(request.Id, []));
    }

    [Fact]
    public async Task StopCancelsBlockingRequestWithoutInventingAnAnswer()
    {
        var controller = new AskUserController();
        using var args = JsonDocument.Parse("{\"question\":\"wait\"}");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var task = controller.AskAsync("c", args.RootElement, _ => Task.CompletedTask, stop.Token);
        Assert.Single(controller.Requests);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Empty(controller.Requests);
    }

    [Fact]
    public async Task NonblockingDeliveryStaysOwnedOnFailureThenSendsAllQuestionsOnce()
    {
        var controller = new AskUserController();
        using var args = JsonDocument.Parse("{\"blocking\":false,\"questions\":[{\"question\":\"first\"},{\"question\":\"second\"}]}");
        int attempts = 0;
        MessageSource? delivered = null;
        var result = await controller.AskAsync("c", args.RootElement, source =>
        {
            if (++attempts == 1) throw new IOException("injected queue refusal");
            delivered = source;
            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken);
        Assert.Contains("queued", result.Content);
        var request = Assert.Single(controller.Requests);
        UserAnswer[] answers = [new([], "chosen", true), new([], null, false)];
        await Assert.ThrowsAsync<IOException>(() => controller.SubmitAsync(request.Id, answers));
        Assert.False(Assert.Single(controller.Requests).Delivering);
        Assert.True(await controller.SubmitAsync(request.Id, answers));
        var source = Assert.IsType<MessageSource>(delivered);
        Assert.Equal(MessageSource.AskUserKind, source.Kind);
        Assert.Equal(new[] { new MessageSourceAskUser("first", "chosen"), new MessageSourceAskUser("second", null) }, source.AskUser);
        Assert.Equal("first\nchosen\n\nsecond\n(No answer)", source.AskUserReadableText());
        Assert.False(await controller.SubmitAsync(request.Id, answers));
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task NonblockingAnswerBodyJoinsChoicesThenTypedText()
    {
        var controller = new AskUserController();
        using var args = JsonDocument.Parse("{\"blocking\":false,\"questions\":[{\"question\":\"pick\",\"options\":[\"one\",\"two\"],\"allow_multiple\":true}]}");
        MessageSource? delivered = null;
        await controller.AskAsync("c", args.RootElement, source => { delivered = source; return Task.CompletedTask; },
            TestContext.Current.CancellationToken);
        var request = Assert.Single(controller.Requests);
        Assert.True(await controller.SubmitAsync(request.Id, [new(["one", "two"], "and a note", true)]));
        var source = Assert.IsType<MessageSource>(delivered);
        var item = Assert.Single(source.AskUser!);
        Assert.Equal("one, two\nand a note", item.Answer);
        Assert.Equal("pick\none, two\nand a note", source.AskUserReadableText());
    }
}
