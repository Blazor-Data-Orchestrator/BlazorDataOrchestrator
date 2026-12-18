using System.IO.Compression;
using System.Text;
using BlazorDataOrchestrator.Core;
using BlazorDataOrchestrator.Core.Configuration;
using BlazorDataOrchestrator.Core.Services;

namespace BlazorOrchestrator.Web.Services;

/// <summary>
/// Service for creating NuGet packages from job code in the web context.
/// </summary>
public class WebNuGetPackageService
{
    private readonly ILogger<WebNuGetPackageService> _logger;
    private readonly JobManager _jobManager;
    private readonly EditorFileStorageService _fileStorage;
    private readonly JobCodeEditorService _editorService;

    public WebNuGetPackageService(
        ILogger<WebNuGetPackageService> logger,
        JobManager jobManager,
        EditorFileStorageService fileStorage,
        JobCodeEditorService editorService)
    {
        _logger = logger;
        _jobManager = jobManager;
        _fileStorage = fileStorage;
        _editorService = editorService;
    }

    /// <summary>
    /// Creates a NuGet package from the job code model.
    /// </summary>
    /// <param name="codeModel">The job code model containing code and configuration.</param>
    /// <param name="packageId">The package identifier.</param>
    /// <param name="version">The package version (auto-generated if not provided).</param>
    /// <param name="jobId">Optional job ID to include in configuration.json.</param>
    /// <returns>Tuple containing the package stream, filename, and version.</returns>
    public async Task<(MemoryStream PackageStream, string FileName, string Version)> CreatePackageAsync(
        JobCodeModel codeModel,
        string packageId = "BlazorDataOrchestrator.Job",
        string? version = null,
        int jobId = 0)
    {
        version ??= $"1.0.{DateTime.Now:yyyyMMddHHmmss}";
        
        // Add suffix for Python packages
        var suffix = codeModel.Language.ToLower() == "python" ? ".PYTHON" : "";
        var fullPackageId = $"{packageId}{suffix}";
        var fileName = $"{fullPackageId}.{version}.nupkg";

        _logger.LogInformation("Creating NuGet package: {FileName}", fileName);

        var packageStream = new MemoryStream();

        using (var archive = new ZipArchive(packageStream, ZipArchiveMode.Create, true))
        {
            // Add .nuspec file (including dependencies if available)
            var nuspecContent = GenerateNuspec(fullPackageId, version, codeModel.Language, codeModel.Dependencies);
            await AddEntryAsync(archive, $"{fullPackageId}.nuspec", nuspecContent);

            // Add code files based on language
            var contentBasePath = "contentFiles/any/any";
            var codeFolder = codeModel.Language.ToLower() == "python" ? "CodePython" : "CodeCSharp";
            var mainFileName = codeModel.Language.ToLower() == "python" ? "main.py" : "main.cs";

            if (codeModel.Language.ToLower() == "csharp")
            {
                await AddEntryAsync(archive, $"{contentBasePath}/{codeFolder}/{mainFileName}", codeModel.MainCode);
            }
            else if (codeModel.Language.ToLower() == "python")
            {
                await AddEntryAsync(archive, $"{contentBasePath}/{codeFolder}/{mainFileName}", codeModel.MainCode);
                
                if (!string.IsNullOrEmpty(codeModel.RequirementsTxt))
                {
                    await AddEntryAsync(archive, $"{contentBasePath}/{codeFolder}/requirements.txt", codeModel.RequirementsTxt);
                }
            }

            // Add additional code files
            foreach (var kvp in codeModel.AdditionalCodeFiles)
            {
                await AddEntryAsync(archive, $"{contentBasePath}/{codeFolder}/{kvp.Key}", kvp.Value);
            }

            // Add configuration.json with SelectedLanguage, LastJobId, and LastJobInstanceId
            var configJson = $"{{\"SelectedLanguage\": \"{codeModel.Language}\", \"LastJobId\": {jobId}, \"LastJobInstanceId\": 0}}";
            await AddEntryAsync(archive, $"{contentBasePath}/configuration.json", configJson);

            // Add appsettings files: shared base plus one dotted overlay per environment.
            // Reserved connection strings are stored blank; the Agent injects host values at run time.
            var reserved = ReservedConnectionStrings.Empty;

            var baseAppSettings = string.IsNullOrWhiteSpace(codeModel.AppSettings)
                ? _editorService.GetDefaultAppSettings()
                : codeModel.AppSettings;

            await AddEntryAsync(archive,
                $"{contentBasePath}/{codeFolder}/{JobEnvironments.BaseFileName}",
                AppSettingsResolver.ApplyReserved(baseAppSettings, reserved));

            foreach (var env in JobEnvironments.All)
            {
                var content = codeModel.EnvironmentAppSettings.TryGetValue(env, out var c) && !string.IsNullOrWhiteSpace(c)
                    ? c
                    : _editorService.GetDefaultAppSettings(env);

                await AddEntryAsync(archive,
                    $"{contentBasePath}/{codeFolder}/{JobEnvironments.GetFileName(env)}",
                    AppSettingsResolver.ApplyReserved(content, reserved));
            }

            // Add [Content_Types].xml (required for NuGet)
            var contentTypesXml = GenerateContentTypesXml();
            await AddEntryAsync(archive, "[Content_Types].xml", contentTypesXml);

            // Add _rels/.rels (required for NuGet)
            var relsXml = GenerateRelsXml(fullPackageId);
            await AddEntryAsync(archive, "_rels/.rels", relsXml);
        }

        packageStream.Position = 0;
        
        _logger.LogInformation("Package created successfully: {FileName} ({Size} bytes)", 
            fileName, packageStream.Length);

        return (packageStream, fileName, version);
    }

    /// <summary>
    /// Uploads a package to blob storage and associates it with a job.
    /// </summary>
    /// <param name="jobId">The job ID.</param>
    /// <param name="packageStream">The package stream.</param>
    /// <param name="fileName">The package filename.</param>
    /// <returns>The blob name of the uploaded package.</returns>
    public async Task<string> UploadPackageAsync(
        int jobId,
        MemoryStream packageStream,
        string fileName,
        PackageVersionContext? version = null)
    {
        _logger.LogInformation("Uploading package {FileName} for job {JobId}", fileName, jobId);
        
        packageStream.Position = 0;
        var blobName = await _jobManager.UploadJobPackageAsync(
            jobId,
            packageStream,
            fileName,
            version ?? new PackageVersionContext(PackageVersionSources.Upload));
        
        _logger.LogInformation("Package uploaded as: {BlobName}", blobName);
        
        return blobName;
    }

    /// <summary>
    /// Creates and uploads a package in one operation.
    /// </summary>
    /// <param name="jobId">The job ID.</param>
    /// <param name="codeModel">The job code model.</param>
    /// <returns>The blob name of the uploaded package.</returns>
    public async Task<string> CreateAndUploadPackageAsync(
        int jobId,
        JobCodeModel codeModel,
        PackageVersionContext? version = null)
    {
        var (packageStream, fileName, _) = await CreatePackageAsync(codeModel, jobId: jobId);
        
        try
        {
            return await UploadPackageAsync(jobId, packageStream, fileName, version);
        }
        finally
        {
            await packageStream.DisposeAsync();
        }
    }

    private string GenerateNuspec(string packageId, string version, string language, List<NuGetDependencyInfo>? dependencies = null)
    {
        var dependenciesXml = "";
        
        if (dependencies?.Any() == true)
        {
            var depElements = string.Join("\n      ", 
                dependencies.Select(d => $@"<dependency id=""{d.PackageId}"" version=""{d.Version}"" />"));
            
            dependenciesXml = $@"
    <dependencies>
      <group targetFramework=""net10.0"">
      {depElements}
      </group>
    </dependencies>";
        }
        
        return $@"<?xml version=""1.0"" encoding=""utf-8""?>
<package xmlns=""http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"">
  <metadata>
    <id>{packageId}</id>
    <version>{version}</version>
    <authors>BlazorDataOrchestrator</authors>
    <description>Auto-generated job package ({language})</description>
    <contentFiles>
      <files include=""**/*"" buildAction=""Content"" copyToOutput=""true"" />
    </contentFiles>{dependenciesXml}
  </metadata>
</package>";
    }

    private string GenerateContentTypesXml()
    {
        return @"<?xml version=""1.0"" encoding=""utf-8""?>
<Types xmlns=""http://schemas.openxmlformats.org/package/2006/content-types"">
  <Default Extension=""rels"" ContentType=""application/vnd.openxmlformats-package.relationships+xml"" />
  <Default Extension=""nuspec"" ContentType=""application/octet"" />
  <Default Extension=""cs"" ContentType=""text/plain"" />
  <Default Extension=""py"" ContentType=""text/plain"" />
  <Default Extension=""json"" ContentType=""application/json"" />
  <Default Extension=""txt"" ContentType=""text/plain"" />
</Types>";
    }

    private string GenerateRelsXml(string packageId)
    {
        return $@"<?xml version=""1.0"" encoding=""utf-8""?>
<Relationships xmlns=""http://schemas.openxmlformats.org/package/2006/relationships"">
  <Relationship Type=""http://schemas.microsoft.com/packaging/2010/07/manifest"" Target=""/{packageId}.nuspec"" Id=""R1"" />
</Relationships>";
    }

    private async Task AddEntryAsync(ZipArchive archive, string entryName, string content)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
        await writer.WriteAsync(content);
    }
}
