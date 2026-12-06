using System.Net;
using System.Text.Json;
using Elib2Ebook.DomainServices.Misc;

namespace Elib2Ebook.DomainServices.Tests.Configs;

public sealed class OperationReportTests
{
    [Theory]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public void ServerFailureKeepsStatusAndStageWithoutBeingReportedAsParserOrTransportFailure(int status)
    {
        var error = new InvalidOperationException("private-wrapper",
            new HttpRequestException("private-response", null, (HttpStatusCode)status));
        var failure = DownloadFailure.Describe(error, DownloadStage.Preview);
        Assert.Equal(DownloadFailureCategory.ServerError, failure.Category);
        Assert.Equal(status, failure.HttpStatus);
        Assert.Equal(DownloadStage.Preview, failure.Stage);
        Assert.Contains($"HTTP {status}", failure.UserSummary);
        Assert.DoesNotContain("private-", JsonSerializer.Serialize(failure));
    }

    [Fact]
    public void ReportKeepsCorrelationAndSurvivesOrdinaryRedactionWithoutSecrets()
    {
        var report = new OperationReport();
        using var scope = report.Activate();
        report.SetStage(DownloadStage.Downloading);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://user:private-password@example.org/books/private-slug?token=private-token");
        request.Headers.Add("Authorization", "Bearer private-bearer");
        var id = report.StartRequest(request);
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        report.RequestHeaders(id, response, 5000, 100);
        var exception = new HttpRequestException("private-token", null, HttpStatusCode.TooManyRequests);
        report.RequestFailed(id, exception);
        report.Fail(exception);
        var lines = report.ExportLines().Where(l => l.StartsWith("# E2E-REPORT ")).Select(LogText.Clean).ToArray();
        Assert.NotEmpty(lines);
        foreach (var line in lines)
        {
            Assert.DoesNotContain("private-", line);
            using var json = JsonDocument.Parse(line[13..]);
            Assert.Equal(1, json.RootElement.GetProperty("Schema").GetInt32());
            Assert.Equal(report.OperationId, json.RootElement.GetProperty("OperationId").GetString());
        }
        Assert.Equal(DownloadFailureCategory.RateLimited, report.Failure.Category);
        Assert.Equal(429, report.Failure.HttpStatus);
    }

    [Fact]
    public void RecordedFailureKeepsOriginalStageWithoutWrappingException()
    {
        var error = new HttpRequestException("failure", null, HttpStatusCode.Forbidden);
        var failure = DownloadFailure.Remember(error, DownloadStage.Authorization);
        Assert.Same(failure, DownloadFailure.Describe(error, DownloadStage.Saving));
        Assert.Equal(DownloadFailureCategory.AccessDenied, failure.Category);
        Assert.Equal(DownloadStage.Authorization, failure.Stage);
        Assert.Equal(403, failure.HttpStatus);
    }

    [Fact]
    public void CancellationAndStorageFailureAreNotNetworkTimeouts()
    {
        Assert.Equal(DownloadFailureCategory.Cancelled, DownloadFailure.Describe(new TaskCanceledException(), DownloadStage.Downloading, true).Category);
        Assert.Equal(DownloadFailureCategory.Timeout, DownloadFailure.Describe(new TaskCanceledException(), DownloadStage.Downloading).Category);
        Assert.Equal(DownloadFailureCategory.Storage, DownloadFailure.Describe(new IOException("disk full"), DownloadStage.Saving).Category);
        Assert.Equal(DownloadFailureCategory.IncompleteContent, DownloadFailure.Describe(new IncompleteBookException("missing chapter"), DownloadStage.Validation).Category);
    }

    [Fact]
    public async Task ParallelOperationsDoNotShareTheirContext()
    {
        async Task<string> Run()
        {
            var report = new OperationReport();
            using var scope = report.Activate();
            await Task.Yield();
            Assert.Same(report, OperationReport.Current);
            return report.OperationId;
        }
        var ids = await Task.WhenAll(Run(), Run());
        Assert.NotEqual(ids[0], ids[1]);
        Assert.Null(OperationReport.Current);
    }

    [Fact]
    public void InvalidOutputAfterBuildingIsNotACompletedOperationOrAnInventedHttpException()
    {
        var report = new OperationReport();
        report.SetStage(DownloadStage.Completed);
        report.OutputValidationFailed();
        Assert.Equal(DownloadStage.Validation, report.Stage);
        Assert.Equal(DownloadFailureCategory.InvalidOutput, report.Failure.Category);
        Assert.Null(report.Failure.HttpStatus);
        Assert.Null(report.Failure.ExceptionType);
        Assert.Contains("Готовый файл", report.Failure.UserSummary);
        using var summary = JsonDocument.Parse(report.ExportLines().Last()[13..]);
        Assert.Equal("InvalidOutput", summary.RootElement.GetProperty("Failure").GetProperty("Category").GetString());
        Assert.Equal("Validation", summary.RootElement.GetProperty("Stage").GetString());
    }

    [Fact]
    public void ProbeBudgetIsSeparateFromUserCancellationAndDoesNotReplaceAnEarlierHttpError()
    {
        var expired = new OperationReport();
        expired.Fail(new OperationCanceledException(), cancelled: true);
        expired.ProbeBudgetExpired();
        Assert.Equal(DownloadFailureCategory.DiagnosticTimeout, expired.Failure.Category);
        var rejected = new OperationReport();
        rejected.Fail(new HttpRequestException("rejected", null, HttpStatusCode.Forbidden));
        rejected.ProbeBudgetExpired();
        Assert.Equal(DownloadFailureCategory.AccessDenied, rejected.Failure.Category);
        Assert.Equal(403, rejected.Failure.HttpStatus);
    }
}
