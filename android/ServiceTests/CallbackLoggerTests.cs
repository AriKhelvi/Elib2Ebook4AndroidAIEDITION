using E2E.Droid.Services;
using Microsoft.Extensions.Logging;
using Elib2Ebook.DomainServices.Misc;

namespace ServiceTests;

public class CallbackLoggerTests
{
    [Fact]
    public void PrivateTraceKeepsFullExceptionAndSecretsButPublicOutputsRemainRedacted()
    {
        var directory = Path.Combine(Path.GetTempPath(), "e2e-private-logger-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var normal = new List<string>();
            var warnings = new List<string>();
            var debug = new List<string>();
            using (var trace = new FullDiagnosticTrace(directory))
            {
                var logger = new CallbackLogger(normal.Add, warnings.Add, debug.Add, fullTrace: trace);
                logger.LogWarning(new InvalidOperationException("password=private-exception-value"),
                    "{Dump}", "Authorization: Bearer private-auth-value\n continuation-secret");
                logger.LogDebug("{Dump}", "token=private-debug-value");
            }
            var privateText = string.Join("\n", Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Select(File.ReadAllText));
            Assert.Contains("private-auth-value", privateText);
            Assert.Contains("private-debug-value", privateText);
            Assert.Contains("private-exception-value", privateText);
            Assert.Contains(nameof(InvalidOperationException), privateText);
            var publicText = string.Join("\n", normal.Concat(warnings).Concat(debug));
            Assert.DoesNotContain("private-", publicText);
            Assert.DoesNotContain("continuation-secret", publicText);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public void PrivateTraceEnablesDebugWithoutSendingItToPublicLog()
    {
        var directory = Path.Combine(Path.GetTempPath(), "e2e-private-debug-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var normal = new List<string>();
            using (var trace = new FullDiagnosticTrace(directory))
            {
                var logger = new CallbackLogger(normal.Add, fullTrace: trace);
                Assert.True(logger.IsEnabled(LogLevel.Trace));
                logger.LogTrace("token=private-trace-only");
            }
            Assert.Empty(normal);
            Assert.Contains("private-trace-only", string.Join("\n", Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Select(File.ReadAllText)));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public void NormalLogDoesNotFormatOrWriteDebugMessages()
    {
        var messages = new List<string>();
        var logger = new CallbackLogger(messages.Add);
        Assert.False(logger.IsEnabled(LogLevel.Debug));
        logger.Log(LogLevel.Debug, default, "hidden", null, (_, _) => throw new Exception("must not format"));
        logger.LogInformation("Загрузка");
        Assert.Equal(new[] { "Загрузка" }, messages);
    }

    [Fact]
    public void DebugGoesOnlyToDetailedLogAndRedactsMultilineSecrets()
    {
        var normal = new List<string>();
        var warnings = new List<string>();
        var debug = new List<string>();
        var logger = new CallbackLogger(normal.Add, warnings.Add, debug.Add);
        logger.LogDebug("{Dump}", "этап\nAuthorization: Bearer secret-one\n secret-two\nsid=secret-three\nконец");
        Assert.True(logger.IsEnabled(LogLevel.Debug));
        Assert.Empty(normal);
        Assert.Empty(warnings);
        Assert.Equal(5, debug.Count);
        Assert.Equal("конец", debug[^1]);
        Assert.DoesNotContain("secret-", string.Join("\n", debug));
        logger.LogWarning("Ошибка");
        Assert.Single(normal);
        Assert.Single(warnings);
    }
}
