using System.Net;
using System.Text;
using Avalonia.Headless.XUnit;
using CraftDriver.App.Services;
using CraftDriver.Core.Config;
using CraftDriver.Core.Graph;
using CraftDriver.Core.Ipc;

namespace CraftDriver.UiTests;

/// <summary>
/// <c>craftdriver library add &lt;url&gt;</c>: escolha da conta, resolução da URL e entrega da biblioteca à instância em
/// execução (IPC "add-library") ou gravação direta no config.json quando não há instância.
/// </summary>
[Collection("host-isolado")]
public class LibraryCliTests
{
    const string SiteUrl = "https://novolare.sharepoint.com/sites/setor";

    sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(send(request));
    }

    static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    /// <summary>Site "Setor" com as bibliotecas Documentos e TI.</summary>
    static GraphClient FakeGraph() => new((_, _) => Task.FromResult("tk"), new HttpClient(new Handler(r =>
    {
        var path = Uri.UnescapeDataString(r.RequestUri!.AbsolutePath);
        if (path.EndsWith("/sites/s1/drives"))
            return Json($$"""
                {"value":[
                  {"id":"dDocs","name":"Documentos","driveType":"documentLibrary","webUrl":"{{SiteUrl}}/Shared%20Documents"},
                  {"id":"dTI","name":"TI","driveType":"documentLibrary","webUrl":"{{SiteUrl}}/TI"}]}
                """);
        // biblioteca TI: só existe a pasta "BackUp PFsense"
        if (path.EndsWith("/drives/dTI/root")) return Json("""{"id":"raiz","name":"root","folder":{}}""");
        if (path.EndsWith("/drives/dTI/items/raiz/children"))
            return Json("""{"value":[{"id":"p1","name":"BackUp PFsense","folder":{}}]}""");
        if (path.Contains("/drives/dTI/items/raiz:/"))
            return path.EndsWith("/BackUp PFsense:")
                ? Json("""{"id":"p1","name":"BackUp PFsense","folder":{}}""")
                : Json("""{"error":{"code":"itemNotFound","message":"not found"}}""", HttpStatusCode.NotFound);
        if (path.EndsWith(":/sites/setor"))
            return Json($$"""{"id":"s1","displayName":"Setor","webUrl":"{{SiteUrl}}"}""");
        return Json("""{"error":{"code":"itemNotFound","message":"not found"}}""", HttpStatusCode.NotFound);
    })));

    sealed class Env : IDisposable
    {
        public readonly string Home = Path.Combine(Path.GetTempPath(), "craftdriver-lib-" + Guid.NewGuid().ToString("N")[..8]);
        public string Socket => Path.Combine(Home, "sock");
        public string Mount => Path.Combine(Home, "OneDrive");
        public readonly StringWriter Out = new(), Err = new();
        public readonly List<string> ClientsFor = [];

        public Env(params AccountConfig[] accounts)
        {
            Environment.SetEnvironmentVariable("CRAFTDRIVER_HOME", Home);
            Directory.CreateDirectory(Path.Combine(Home, "config"));
            var cfg = new AppConfig { MountPoint = Mount, CacheDir = Path.Combine(Home, "cache") };
            cfg.Accounts.AddRange(accounts);
            cfg.Save();
        }

        public Task<int> Run(params string[] args) => LibraryCli.RunAsync(["library", .. args], Out, Err,
            (_, acc) => { ClientsFor.Add(acc.Username); return Task.FromResult(FakeGraph()); }, Socket);

        public void Dispose()
        {
            try { Directory.Delete(Home, true); } catch { }
        }
    }

    static AccountConfig Work(string id, string user) => new() { Id = id, Username = user, Type = "business" };
    static AccountConfig Personal => new() { Id = "p1", Username = "eu@outlook.com", Type = "personal" };

    // ---------- argumentos ----------

    [Fact]
    public void Parse_aceita_opcoes_nas_duas_formas()
    {
        var (opt, err) = LibraryCli.Parse(["library", "add", SiteUrl + "/TI", "--account", "ti@novolare.com", "--library=TI", "--name", "Backups TI"]);
        Assert.Null(err);
        Assert.Equal(SiteUrl + "/TI", opt!.Url);
        Assert.Equal("ti@novolare.com", opt.Account);
        Assert.Equal("TI", opt.Library);
        Assert.Equal("Backups TI", opt.Name);
    }

    [Theory]
    [InlineData("library")]
    [InlineData("library add")]
    [InlineData("library remove https://x.sharepoint.com/sites/a")]
    [InlineData("library add https://x.sharepoint.com/sites/a --biblioteca TI")]
    [InlineData("library add https://x.sharepoint.com/sites/a --name")]
    [InlineData("library add https://x.sharepoint.com/sites/a outra-url")]
    public void Parse_recusa_uso_errado(string line)
    {
        var args = line.Split(' ');
        var (opt, err) = LibraryCli.Parse(args);
        Assert.Null(opt);
        Assert.Contains("craftdriver library add", err);
    }

    // ---------- conta ----------

    [Fact]
    public async Task Sem_conta_corporativa_pede_login_work_sem_consultar_a_graph()
    {
        using var env = new Env(Personal);
        Assert.Equal(1, await env.Run("add", SiteUrl + "/TI"));
        Assert.Contains("craftdriver login --work", env.Err.ToString());
        Assert.Empty(env.ClientsFor);
        Assert.Empty(AppConfig.Load().Drives);
    }

    [Fact]
    public async Task Duas_contas_corporativas_exigem_account()
    {
        using var env = new Env(Work("w1", "a@novolare.com"), Work("w2", "b@novolare.com"));
        Assert.Equal(1, await env.Run("add", SiteUrl + "/TI"));
        Assert.Contains("--account", env.Err.ToString());
        Assert.Contains("a@novolare.com", env.Err.ToString());
        Assert.Contains("b@novolare.com", env.Err.ToString());
        Assert.Empty(env.ClientsFor);

        Assert.Equal(0, await env.Run("add", SiteUrl + "/TI", "--account", "B@novolare.com"));
        Assert.Equal(["b@novolare.com"], env.ClientsFor);
        Assert.Equal("w2", Assert.Single(AppConfig.Load().Drives).AccountId);
    }

    [Fact]
    public async Task Account_desconhecida_da_erro()
    {
        using var env = new Env(Work("w1", "a@novolare.com"));
        Assert.Equal(1, await env.Run("add", SiteUrl, "--account", "x@novolare.com"));
        Assert.Contains("x@novolare.com", env.Err.ToString());
        Assert.Empty(env.ClientsFor);
    }

    // ---------- sem instância: grava o config.json ----------

    [Fact]
    public async Task Sem_instancia_grava_a_biblioteca_no_config()
    {
        using var env = new Env(Personal, Work("w1", "ti@novolare.com"));
        Assert.Equal(0, await env.Run("add", SiteUrl + "/TI/BackupPfsense"));
        var d = Assert.Single(AppConfig.Load().Drives);
        Assert.Equal("dTI", d.DriveId);
        Assert.Equal("w1", d.AccountId);
        Assert.Equal("Setor - TI", d.DisplayName);
        Assert.Equal("documentLibrary", d.Kind);
        var o = env.Out.ToString();
        Assert.Contains(Path.Combine(env.Mount, "Setor - TI", "BackupPfsense"), o);
        Assert.Contains("não existe", env.Err.ToString()); // a pasta da URL não existe na biblioteca falsa

        // de novo: não duplica e avisa
        Assert.Equal(0, await env.Run("add", SiteUrl + "/TI"));
        Assert.Single(AppConfig.Load().Drives);
        Assert.Contains("já", env.Out.ToString());
    }

    [Fact]
    public async Task Pasta_inexistente_avisa_com_a_parecida_e_adiciona_mesmo_assim()
    {
        using var env = new Env(Work("w1", "ti@novolare.com"));
        Assert.Equal(0, await env.Run("add", SiteUrl + "/TI/BackupPfsense"));
        Assert.Contains("Aviso: A pasta \"BackupPfsense\" não existe", env.Err.ToString());
        Assert.Contains("BackUp PFsense", env.Err.ToString());
        Assert.Single(AppConfig.Load().Drives);
    }

    [Fact]
    public async Task Pasta_existente_nao_avisa()
    {
        using var env = new Env(Work("w1", "ti@novolare.com"));
        Assert.Equal(0, await env.Run("add", SiteUrl + "/TI/BackUp%20PFsense"));
        Assert.DoesNotContain("Aviso", env.Err.ToString());
        Assert.Contains(Path.Combine(env.Mount, "Setor - TI", "BackUp PFsense"), env.Out.ToString());
    }

    [Fact]
    public async Task Url_ambigua_lista_bibliotecas_e_nao_grava()
    {
        using var env = new Env(Work("w1", "ti@novolare.com"));
        Assert.Equal(1, await env.Run("add", SiteUrl));
        var e = env.Err.ToString();
        Assert.Contains("--library", e);
        Assert.Contains("Documentos", e);
        Assert.Contains("TI", e);
        Assert.Empty(AppConfig.Load().Drives);

        Assert.Equal(0, await env.Run("add", SiteUrl, "--library", "documentos", "--name", "Docs do setor"));
        Assert.Equal("Docs do setor", Assert.Single(AppConfig.Load().Drives).DisplayName);
    }

    // ---------- com instância: entrega por IPC ----------

    [Fact]
    public async Task Com_instancia_entrega_por_ipc_e_nao_toca_no_config()
    {
        using var env = new Env(Work("w1", "ti@novolare.com"));
        AddLibraryRequest? got = null;
        using var server = new IpcServer(env.Socket, r =>
        {
            if (r.Cmd == "add-library") got = IpcJson.DeserializeAddLibrary(r.Args[0]);
            return Task.FromResult(new IpcResponse(true, "resposta da instância"));
        });
        Assert.Equal(0, await env.Run("add", SiteUrl + "/TI/BackupPfsense", "--name", "Backups"));
        Assert.NotNull(got);
        Assert.Equal("w1", got.AccountId);
        Assert.Equal("dTI", got.Drive.Id);
        Assert.Equal("s1", got.Site.Id);
        Assert.Equal("Backups", got.DisplayName);
        Assert.Equal("BackupPfsense", got.FolderPath);
        Assert.Contains("resposta da instância", env.Out.ToString());
        Assert.Empty(AppConfig.Load().Drives);
    }

    [Fact]
    public async Task Instancia_que_recusa_da_saida_1()
    {
        using var env = new Env(Work("w1", "ti@novolare.com"));
        using var server = new IpcServer(env.Socket, _ => Task.FromResult(new IpcResponse(false, "recusado")));
        Assert.Equal(1, await env.Run("add", SiteUrl + "/TI"));
        Assert.Contains("recusado", env.Err.ToString());
    }

    // ---------- lado da instância (AppHost) ----------

    static AppHost NewHost(string home)
    {
        Environment.SetEnvironmentVariable("CRAFTDRIVER_HOME", home);
        Directory.CreateDirectory(Path.Combine(home, "config"));
        File.WriteAllText(Path.Combine(home, "config", "config.json"),
            $$"""{ "MountPoint": "{{home}}/OneDrive", "CacheDir": "{{home}}/cache" }""");
        return Task.Run(() => AppHost.CreateAsync()).GetAwaiter().GetResult();
    }

    static string Payload(string account, string folder = "") => IpcJson.Serialize(new AddLibraryRequest(account,
        new SiteInfo("s1", "Setor", SiteUrl), new GraphDrive("dTI", "TI", "documentLibrary", SiteUrl + "/TI", 0, 0), null, folder));

    [AvaloniaFact]
    public async Task Instancia_adiciona_biblioteca_pedida_pelo_terminal()
    {
        var home = Path.Combine(Path.GetTempPath(), "craftdriver-lib-host-" + Guid.NewGuid().ToString("N")[..8]);
        var host = NewHost(home);
        try
        {
            host.Config.Accounts.Add(Work("w1", "ti@novolare.com"));
            host.HasTokensForTests = id => Task.FromResult(id == "w1");
            var changed = 0;
            host.AccountsChanged += () => changed++;

            var resp = await host.HandleIpcAsync(new("add-library", [Payload("w1", "BackupPfsense")]));
            Assert.True(resp.Ok, resp.Text);
            Assert.Contains(Path.Combine(host.Config.MountPoint, "Setor - TI", "BackupPfsense"), resp.Text);
            Assert.Equal(1, changed);
            Assert.Contains(host.Config.Drives, d => d.DriveId == "dTI" && d.AccountId == "w1");
            Assert.Contains(AppConfig.Load().Drives, d => d.DriveId == "dTI"); // gravado no disco

            var again = await host.HandleIpcAsync(new("add-library", [Payload("w1")]));
            Assert.True(again.Ok);
            Assert.Contains("já", again.Text);
            Assert.Single(host.Config.Drives);
        }
        finally
        {
            host.Engine.Stop();
            try { Directory.Delete(home, true); } catch { }
        }
    }

    [AvaloniaFact]
    public async Task Instancia_recusa_pedido_invalido_conta_desconhecida_e_sem_tokens()
    {
        var home = Path.Combine(Path.GetTempPath(), "craftdriver-lib-host-" + Guid.NewGuid().ToString("N")[..8]);
        var host = NewHost(home);
        try
        {
            Assert.False((await host.HandleIpcAsync(new("add-library", ["{}"]))).Ok);
            Assert.False((await host.HandleIpcAsync(new("add-library", []))).Ok);

            var unknown = await host.HandleIpcAsync(new("add-library", [Payload("w9")]));
            Assert.False(unknown.Ok);
            Assert.Contains("conta", unknown.Text);

            // conta na configuração, mas sem tokens no cache desta instância (MSAL real, cache vazio)
            host.Config.Accounts.Add(Work("w1", "ti@novolare.com"));
            var noTokens = await host.HandleIpcAsync(new("add-library", [Payload("w1")]));
            Assert.False(noTokens.Ok);
            Assert.Contains("tokens", noTokens.Text);
            Assert.Empty(host.Config.Drives);
        }
        finally
        {
            host.Engine.Stop();
            try { Directory.Delete(home, true); } catch { }
        }
    }
}
