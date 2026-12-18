using BlazorOrchestrator.Web.Services;
using BlazorOrchestrator.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BlazorOrchestrator.Web.Tests;

public class JobCodeEditorServiceTests
{
    private static readonly string[] AllAppSettings =
    {
        "appsettings.json",
        "appsettings.Development.json",
        "appsettings.Staging.json",
        "appsettings.Production.json"
    };

    // GetFileListForLanguage touches none of the injected dependencies.
    private static JobCodeEditorService CreateService() =>
        new(null!, null!, NullLogger<JobCodeEditorService>.Instance, null!);

    [Theory(DisplayName = "O4: the Python editor lists all four appsettings files")]
    [Trait("Category", "Contract")]
    [InlineData("python")]
    [InlineData("py")]
    [InlineData("Python")]
    public void GetFileListForLanguage_Python_ContainsAllFourAppSettings(string language)
    {
        var files = CreateService().GetFileListForLanguage(language);

        Assert.Equal(new[] { "main.py", "requirements.txt" }.Concat(AllAppSettings), files);
    }

    [Theory(DisplayName = "O4: the C# editor lists all four appsettings files")]
    [Trait("Category", "Contract")]
    [InlineData("csharp")]
    [InlineData("cs")]
    [InlineData("anything-else")]
    public void GetFileListForLanguage_CSharp_ContainsAllFourAppSettings(string language)
    {
        var files = CreateService().GetFileListForLanguage(language);

        Assert.Equal(new[] { "main.cs" }.Concat(AllAppSettings).Append("BlazorDataOrchestrator.Job.nuspec"), files);
    }

    [Fact(DisplayName = "T2: the generated Python template marks failed instances without storing error parameters")]
    [Trait("Category", "Contract")]
    public void GetDefaultTemplate_Python_UsesJobInstanceForErrors()
    {
        AssertPythonErrorLogging(CreateService().GetDefaultTemplate("python"));
    }

    [Fact(DisplayName = "T2: the packaged Python template marks failed instances without storing error parameters")]
    [Trait("Category", "Contract")]
    public void PythonTemplateFile_UsesJobInstanceForErrors()
    {
        var template = File.ReadAllText(RepoPaths.Src(
            "BlazorDataOrchestrator.JobCreatorTemplate", "Code", "CodePython", "main.py"));

        AssertPythonErrorLogging(template);
    }

    [Fact(DisplayName = "T2: the generated and packaged Python log_error bodies match")]
    [Trait("Category", "Contract")]
    public void PythonTemplateLogErrorBodies_Match()
    {
        var generated = CreateService().GetDefaultTemplate("python");
        var packaged = File.ReadAllText(RepoPaths.Src(
            "BlazorDataOrchestrator.JobCreatorTemplate", "Code", "CodePython", "main.py"));

        var generatedBody = GetLogErrorBody(generated).Replace("\"\"", "\"", StringComparison.Ordinal);
        var packagedBody = GetLogErrorBody(packaged).Replace("\"\"", "\"", StringComparison.Ordinal);

        Assert.Equal(packagedBody, generatedBody);
    }

    private static void AssertPythonErrorLogging(string template)
    {
        var logErrorBody = GetLogErrorBody(template);

        Assert.DoesNotContain(
            "INSERT INTO JobData (JobId, JobFieldDescription, JobStringValue",
            logErrorBody);
        Assert.DoesNotContain("UPDATE JobInstances", logErrorBody);

        var updateIndex = logErrorBody.IndexOf("UPDATE JobInstance", StringComparison.Ordinal);
        var commitIndex = logErrorBody.IndexOf("self.connection.commit()", StringComparison.Ordinal);
        Assert.True(updateIndex >= 0, "The log_error body must update JobInstance.");
        Assert.True(commitIndex > updateIndex, "The log_error body must commit the JobInstance update.");
        Assert.Contains(
            "INSERT INTO JobData (JobId, JobFieldDescription, JobDateValue, CreatedDate, CreatedBy)",
            template);
        Assert.Contains("VALUES (?, 'Last Job Run Time', ?, GETUTCDATE(), 'JobExecutor')", template);
    }

    private static string GetLogErrorBody(string template)
    {
        var start = template.IndexOf("    def log_error(", StringComparison.Ordinal);
        Assert.True(start >= 0, "The Python template must define log_error.");

        var end = template.IndexOf("    def close(", start, StringComparison.Ordinal);
        Assert.True(end > start, "The log_error definition must precede close.");

        return template[start..end];
    }
}
