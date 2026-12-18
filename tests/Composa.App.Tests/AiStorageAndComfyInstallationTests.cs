using System.Net;
using System.Text.Json;
using Composa.AI;
using Composa.App.AI;

namespace Composa.App.Tests;

public sealed class AiStorageAndComfyInstallationTests
{
    [Fact]
    public void Installed_version_tracks_the_checkout_not_the_original_archive()
    {
        var temp = Directory.CreateTempSubdirectory("composa-version-");
        try
        {
            var root = temp.FullName;
            File.WriteAllText(Path.Combine(root, ManagedComfy.OwnerMarker), "v0.42.0");
            Assert.Null(ManagedComfy.InstalledVersion(root));
            File.WriteAllText(Path.Combine(root, "pyproject.toml"), "[other]\nversion='9.9.9'\n[project]\nversion = '0.48.0'");
            Assert.Equal("0.48.0", ManagedComfy.InstalledVersion(root)?.ToString());
            File.WriteAllText(Path.Combine(root, "comfyui_version.py"), "__version__ = \"0.49.0\"");
            Assert.Equal("0.49.0", ManagedComfy.InstalledVersion(root)?.ToString());
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task Portable_update_uses_only_owned_files_and_rechecks_dependencies_after_self_update()
    {
        var temp = Directory.CreateTempSubdirectory("composa portable ");
        var token = TestContext.Current.CancellationToken;
        try
        {
            var folder = temp.FullName;
            var root = temp.CreateSubdirectory("ComfyUI").FullName;
            var update = temp.CreateSubdirectory("update").FullName;
            var python = Path.Combine(temp.CreateSubdirectory("python_embeded").FullName, "python.exe");
            var installation = new LocalComfyInstallation(root, Path.Combine(root, "models"), python);
            File.WriteAllText(python, "");
            File.WriteAllText(Path.Combine(root, "requirements.txt"), "example");
            File.WriteAllText(Path.Combine(update, "update.py"), "old");
            int calls = 0;
            Task Run(System.Diagnostics.ProcessStartInfo start, CancellationToken cancel)
            {
                Assert.Equal(token, cancel);
                Assert.Equal(python, start.FileName);
                Assert.Equal(update, start.WorkingDirectory);
                Assert.False(start.UseShellExecute);
                Assert.True(start.CreateNoWindow);
                Assert.Equal(new[] { "-s", Path.Combine(update, "update.py"), root, "--stable" }, start.ArgumentList.Take(4));
                if (++calls == 1) File.WriteAllText(Path.Combine(update, "update_new.py"), "new");
                else
                {
                    Assert.Contains("--skip_self_update", start.ArgumentList);
                    Assert.Equal("new", File.ReadAllText(Path.Combine(update, "update.py")));
                    File.WriteAllText(Path.Combine(update, "current_requirements.txt"), "example");
                }
                return Task.CompletedTask;
            }
            await Assert.ThrowsAsync<IOException>(() => ManagedComfy.UpdatePortableAsync(folder, installation, Run, token));
            Assert.Equal(0, calls);
            File.WriteAllText(Path.Combine(folder, ManagedComfy.OwnerMarker), "test");
            await Assert.ThrowsAsync<IOException>(() => ManagedComfy.UpdatePortableAsync(folder, installation, (_, _) => Task.CompletedTask, token));
            await ManagedComfy.UpdatePortableAsync(folder, installation, Run, token);
            Assert.Equal(2, calls);
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task Migration_keeps_old_files_until_verified_cleanup()
    {
        var token = TestContext.Current.CancellationToken;
        var temp = Directory.CreateTempSubdirectory("composa-storage-test-");
        try
        {
            var old = Path.Combine(temp.FullName, "legacy");
            var next = Path.Combine(temp.FullName, "AI");
            var models = Directory.CreateDirectory(Path.Combine(old, "models")).FullName;
            await File.WriteAllTextAsync(Path.Combine(models, "keep.onnx"), "original", token);
            await File.WriteAllTextAsync(Path.Combine(models, "change.onnx"), "original", token);
            await File.WriteAllTextAsync(Path.Combine(models, "incomplete.part"), "unfinished", token);
            await File.WriteAllTextAsync(Path.Combine(old, "settings.json"), "preferences", token);

            await AiStorage.CopyAsync(old, next, null, token);
            Assert.True(File.Exists(Path.Combine(models, "keep.onnx")));
            Assert.False(File.Exists(Path.Combine(next, "models", "incomplete.part")));
            Assert.False(File.Exists(Path.Combine(next, "settings.json")));
            Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(next, "models", "keep.onnx"), token));

            await File.WriteAllTextAsync(Path.Combine(models, "change.onnx"), "modified", token);
            await AiStorage.RemoveVerifiedCopiesAsync(old, next, null, token);
            Assert.False(File.Exists(Path.Combine(models, "keep.onnx")));
            Assert.Equal("modified", await File.ReadAllTextAsync(Path.Combine(models, "change.onnx"), token));
            Assert.True(File.Exists(Path.Combine(old, "settings.json")));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void Download_catalog_matches_the_workflow_category_and_rejects_paths_outside_the_library()
    {
        using var catalog = JsonDocument.Parse("""
            {"models":[
              {"name":"Wrong category","type":"lora","save_path":"default","filename":"sample.safetensors","url":"https://huggingface.co/example/a/resolve/main/sample.safetensors"},
              {"name":"Wrong destination","type":"vae","save_path":"vae/../custom_nodes","filename":"sample.safetensors","url":"https://huggingface.co/example/b/resolve/main/sample.safetensors"},
              {"name":"Correct","type":"vae","save_path":"vae/family","filename":"sample.safetensors","url":"https://huggingface.co/example/c/resolve/main/sample.safetensors"}
            ]}
            """);
        var slot = new WorkflowModelSlot("test", "1", "VAELoader", "vae_name", "sample.safetensors", EngineAssetKind.Vae);
        Assert.Equal("family/sample.safetensors", ComfyModelInstallation.Find(catalog.RootElement, slot, slot.Default)!.Identifier);
        Assert.Null(ComfyModelInstallation.Find(catalog.RootElement, slot, "../sample.safetensors"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Remote_model_installation_uses_the_manager_and_confirms_the_server_has_the_model(bool legacy)
    {
        using var handler = new ModelServer(legacy);
        using var http = new HttpClient(handler);
        using var client = new ComfyClient("https://comfy.example", http);
        var model = new ComfyModelDownload("Sample", "vae", "Test", "default", "sample.safetensors",
            new Uri("https://huggingface.co/example/c/resolve/main/sample.safetensors"));
        await client.InstallModelAsync(model, "vae", TestContext.Current.CancellationToken);
        Assert.True(handler.Started);
        Assert.Equal(2, handler.ModelChecks);
        Assert.Equal(model.Source.AbsoluteUri, handler.QueuedUrl);
    }

    private sealed class ModelServer(bool legacy) : HttpMessageHandler
    {
        internal bool Started { get; private set; }
        internal int ModelChecks { get; private set; }
        internal string? QueuedUrl { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("comfy.example", request.RequestUri!.Host);
            var path = request.RequestUri.AbsolutePath;
            if (path == "/models/vae")
            {
                ModelChecks++;
                return Json(Started ? "[\"sample.safetensors\"]" : "[]");
            }
            if (legacy && path.StartsWith("/api/v2/", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (path.EndsWith("/install_model", StringComparison.Ordinal))
            {
                using var requestBody = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                QueuedUrl = requestBody.RootElement.GetProperty("url").GetString();
                Assert.Equal("sample.safetensors", requestBody.RootElement.GetProperty("filename").GetString());
                return Json("{}");
            }
            if (path.EndsWith("/start", StringComparison.Ordinal))
            {
                Started = true;
                return Json("{}");
            }
            Assert.EndsWith("/status", path);
            return Json("{\"is_processing\":false,\"pending_count\":0}");
        }

        private static HttpResponseMessage Json(string content) =>
            new(HttpStatusCode.OK) { Content = new StringContent(content, System.Text.Encoding.UTF8, "application/json") };
    }
}
