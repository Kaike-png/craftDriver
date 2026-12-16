using System.Net;
using System.Text;
using CraftDriver.Core.Config;
using CraftDriver.Core.Graph;

namespace CraftDriver.Tests;

/// <summary>
/// <c>craftdriver library add &lt;url&gt;</c>: da URL colada (site, biblioteca, pasta ou endereço do navegador) para o
/// site + biblioteca + pasta dentro dela, com a Graph respondida por um servidor falso.
/// </summary>
public class LibraryResolverTests
{
    const string Host = "novolare.sharepoint.com";

    sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(send(request));
    }

    /// <summary>SharePoint falso: sites por caminho (servidor-relativo) e bibliotecas por id de site.</summary>
    sealed class FakeSharePoint
    {
        public readonly Dictionary<string, (string Id, string Name)> Sites = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, List<(string Id, string Name, string UrlPath, string Type)>> Drives = new();
        public readonly List<string> Requests = [];
        /// <summary>Pastas existentes por biblioteca (caminho relativo, com "/").</summary>
        public readonly Dictionary<string, List<string>> Folders = new();
        readonly List<string> _ids = [];

        string IdOf(string drive, string path)
        {
            var key = drive + "|" + path;
            var i = _ids.IndexOf(key);
            if (i < 0)
            {
                _ids.Add(key);
                i = _ids.Count - 1;
            }
            return "f" + i;
        }

        string PathOf(string id) => _ids[int.Parse(id[1..])].Split('|')[1];

        string FolderJson(string drive, string path) =>
            $$$"""{"id":"{{{IdOf(drive, path)}}}","name":"{{{path.Split('/')[^1]}}}","folder":{"childCount":0}}""";

        /// <summary>/drives/{d}/root, /drives/{d}/items/{pai}:/{nome}: e /drives/{d}/items/{pai}/children.</summary>
        HttpResponseMessage Drive(string rest)
        {
            var parts = rest.Split('/', 3);
            if (!Folders.TryGetValue(parts[0], out var folders)) return Json("{}", HttpStatusCode.BadRequest);
            if (parts[1] == "root") return Json(FolderJson(parts[0], ""));
            var tail = parts[2];
            if (tail.EndsWith("/children"))
            {
                var parent = PathOf(tail[..^"/children".Length]);
                var kids = folders.Where(f => (f.Contains('/') ? f[..f.LastIndexOf('/')] : "") == parent)
                    .Select(f => FolderJson(parts[0], f));
                return Json($$"""{"value":[{{string.Join(",", kids)}}]}""");
            }
            var colon = tail.IndexOf(':');
            var parentPath = PathOf(tail[..colon]);
            var name = tail[(colon + 2)..].TrimEnd(':');
            var full = parentPath == "" ? name : parentPath + "/" + name;
            var hit = folders.FirstOrDefault(f => f.Equals(full, StringComparison.OrdinalIgnoreCase));
            return hit == null
                ? Json("""{"error":{"code":"itemNotFound","message":"not found"}}""", HttpStatusCode.NotFound)
                : Json(FolderJson(parts[0], hit));
        }

        public void Site(string path, string id, string name, params (string Id, string Name, string UrlPath)[] libs)
        {
            Sites[path] = (id, name);
            Drives[id] = libs.Select(l => (l.Id, l.Name, l.UrlPath, "documentLibrary")).ToList();
        }

        public GraphClient Client() => new((_, _) => Task.FromResult("tk"), new HttpClient(new Handler(Send)));

        HttpResponseMessage Send(HttpRequestMessage r)
        {
            var path = Uri.UnescapeDataString(r.RequestUri!.AbsolutePath);
            Requests.Add(path);
            const string drives = "/v1.0/drives/";
            if (path.StartsWith(drives)) return Drive(path[drives.Length..]);
            const string sites = "/v1.0/sites/";
            if (!path.StartsWith(sites)) return Json("{}", HttpStatusCode.NotFound);
            var rest = path[sites.Length..];
            if (rest.EndsWith("/drives"))
            {
                var id = rest[..^"/drives".Length];
                if (!Drives.TryGetValue(id, out var libs)) return Json("{}", HttpStatusCode.NotFound);
                var items = libs.Select(l =>
                    $$"""{"id":"{{l.Id}}","name":"{{l.Name}}","driveType":"{{l.Type}}","webUrl":"https://{{Host}}{{Escape(l.UrlPath)}}"}""");
                return Json($$"""{"value":[{{string.Join(",", items)}}]}""");
            }
            // sites/{host}  ou  sites/{host}:{caminho}
            var colon = rest.IndexOf(':');
            var sitePath = colon < 0 ? "/" : rest[(colon + 1)..];
            if (!Sites.TryGetValue(sitePath, out var s))
                return Json("""{"error":{"code":"itemNotFound","message":"Requested site could not be found"}}""", HttpStatusCode.NotFound);
            return Json($$"""{"id":"{{s.Id}}","displayName":"{{s.Name}}","webUrl":"https://{{Host}}{{Escape(sitePath)}}"}""");
        }

        static string Escape(string p) => string.Join('/', p.Split('/').Select(Uri.EscapeDataString));

        static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    static FakeSharePoint Setor()
    {
        var sp = new FakeSharePoint();
        sp.Site("/sites/setor", "s1", "Setor",
            ("dDocs", "Documentos", "/sites/setor/Shared Documents"),
            ("dTI", "TI", "/sites/setor/TI"));
        sp.Folders["dTI"] = ["BackupPfsense", "BackUp PFsense", "Aplicativos"];
        sp.Folders["dDocs"] = ["Pasta A", "Pasta A/Sub", "Relatórios"];
        return sp;
    }

    [Fact]
    public async Task Url_de_pasta_dentro_da_biblioteca_acha_site_biblioteca_e_pasta()
    {
        var sp = Setor();
        var r = await LibraryResolver.ResolveAsync(sp.Client(), $"https://{Host}/sites/setor/TI/BackupPfsense", null, TestContext.Current.CancellationToken);
        Assert.Null(r.Error);
        Assert.Equal("s1", r.Site!.Id);
        Assert.Equal("dTI", r.Drive!.Id);
        Assert.Equal("BackupPfsense", r.FolderPath);
        Assert.Null(r.Warning);
    }

    [Fact]
    public async Task Pasta_que_nao_existe_avisa_e_sugere_parecidas()
    {
        var sp = Setor();
        sp.Folders["dTI"] = ["BackUp PFsense", "Aplicativos"];
        var r = await LibraryResolver.ResolveAsync(sp.Client(), $"https://{Host}/sites/setor/TI/BackupPfsense", null, TestContext.Current.CancellationToken);
        Assert.Equal("dTI", r.Drive!.Id); // a biblioteca serve; só a pasta não existe
        Assert.Null(r.Error);
        Assert.Contains("não existe", r.Warning);
        Assert.Contains("BackUp PFsense", r.Warning);
        Assert.DoesNotContain("Aplicativos", r.Warning);
    }

    [Fact]
    public async Task Subpasta_existente_nao_avisa()
    {
        var sp = Setor();
        var r = await LibraryResolver.ResolveAsync(sp.Client(), $"https://{Host}/sites/setor/Shared%20Documents/Pasta%20A/Sub", null, TestContext.Current.CancellationToken);
        Assert.Equal("Pasta A/Sub", r.FolderPath);
        Assert.Null(r.Warning);
    }

    [Fact]
    public async Task Subpasta_faltando_no_meio_do_caminho_avisa()
    {
        var sp = Setor();
        var r = await LibraryResolver.ResolveAsync(sp.Client(), $"https://{Host}/sites/setor/Shared%20Documents/Pasta%20A/Outra/X", null, TestContext.Current.CancellationToken);
        Assert.Contains("Pasta A/Outra", r.Warning);
    }

    [Fact]
    public async Task Falha_ao_conferir_a_pasta_nao_impede_adicionar()
    {
        var sp = Setor();
        sp.Folders.Clear(); // o servidor falso responde 400 para a biblioteca: a conferência falha
        var r = await LibraryResolver.ResolveAsync(sp.Client(), $"https://{Host}/sites/setor/TI/X", null, TestContext.Current.CancellationToken);
        Assert.Equal("dTI", r.Drive!.Id);
        Assert.Null(r.Error);
        Assert.Null(r.Warning);
    }

    [Fact]
    public async Task Nome_com_espaco_codificado_na_url()
    {
        var sp = Setor();
        var r = await LibraryResolver.ResolveAsync(sp.Client(), $"https://{Host}/sites/setor/Shared%20Documents/Pasta%20A/Sub", null, TestContext.Current.CancellationToken);
        Assert.Equal("dDocs", r.Drive!.Id);
        Assert.Equal("Pasta A/Sub", r.FolderPath);
    }

    [Fact]
    public async Task Endereco_copiado_do_navegador_usa_o_parametro_id()
    {
        var sp = Setor();
        var url = $"https://{Host}/sites/setor/Shared%20Documents/Forms/AllItems.aspx?id=%2Fsites%2Fsetor%2FShared%20Documents%2FRelat%C3%B3rios&viewid=abc";
        var r = await LibraryResolver.ResolveAsync(sp.Client(), url, null, TestContext.Current.CancellationToken);
        Assert.Equal("dDocs", r.Drive!.Id);
        Assert.Equal("Relatórios", r.FolderPath);
    }

    [Fact]
    public async Task Pagina_da_biblioteca_sem_id_e_a_raiz_dela()
    {
        var sp = Setor();
        var r = await LibraryResolver.ResolveAsync(sp.Client(), $"https://{Host}/sites/setor/TI/Forms/AllItems.aspx", null, TestContext.Current.CancellationToken);
        Assert.Equal("dTI", r.Drive!.Id);
        Assert.Equal("", r.FolderPath);
    }

    [Fact]
    public async Task Prefixo_so_vale_em_limite_de_pasta()
    {
        var sp = Setor();
        // "/sites/setor/TIC" não é a biblioteca "/sites/setor/TI"
        var r = await LibraryResolver.ResolveAsync(sp.Client(), $"https://{Host}/sites/setor/TIC/x", null, TestContext.Current.CancellationToken);
        Assert.Null(r.Drive);
        Assert.NotNull(r.Error);
        Assert.Equal(2, r.Libraries.Count);
    }

    [Fact]
    public async Task Site_com_varias_bibliotecas_pede_library()
    {
        var sp = Setor();
        var r = await LibraryResolver.ResolveAsync(sp.Client(), $"https://{Host}/sites/setor", null, TestContext.Current.CancellationToken);
        Assert.Null(r.Drive);
        Assert.Contains("--library", r.Error);
        Assert.Equal(["Documentos", "TI"], r.Libraries.Select(l => l.Name).Order().ToArray());
    }

    [Fact]
    public async Task Opcao_library_escolhe_pelo_nome_sem_diferenciar_maiusculas()
    {
        var sp = Setor();
        var r = await LibraryResolver.ResolveAsync(sp.Client(), $"https://{Host}/sites/setor/", "documentos", TestContext.Current.CancellationToken);
        Assert.Equal("dDocs", r.Drive!.Id);
        Assert.Equal("", r.FolderPath);
    }

    [Fact]
    public async Task Opcao_library_inexistente_lista_as_que_existem()
    {
        var sp = Setor();
        var r = await LibraryResolver.ResolveAsync(sp.Client(), $"https://{Host}/sites/setor", "Financeiro", TestContext.Current.CancellationToken);
        Assert.Null(r.Drive);
        Assert.Contains("Financeiro", r.Error);
        Assert.Equal(2, r.Libraries.Count);
    }

    [Fact]
    public async Task Site_com_uma_biblioteca_escolhe_ela()
    {
        var sp = new FakeSharePoint();
        sp.Site("/sites/rh", "s2", "RH", ("dRh", "Documentos", "/sites/rh/Shared Documents"));
        var r = await LibraryResolver.ResolveAsync(sp.Client(), $"https://{Host}/sites/rh", null, TestContext.Current.CancellationToken);
        Assert.Equal("dRh", r.Drive!.Id);
    }

    [Fact]
    public async Task Subsite_tem_prioridade_sobre_o_site_pai()
    {
        var sp = Setor();
        sp.Site("/sites/setor/Projetos", "s3", "Projetos", ("dProj", "Documentos", "/sites/setor/Projetos/Shared Documents"));
        var r = await LibraryResolver.ResolveAsync(sp.Client(), $"https://{Host}/sites/setor/Projetos/Shared%20Documents/A", null, TestContext.Current.CancellationToken);
        Assert.Equal("s3", r.Site!.Id);
        Assert.Equal("dProj", r.Drive!.Id);
        Assert.Equal("A", r.FolderPath);
    }

    [Fact]
    public async Task Site_inexistente_da_erro_claro()
    {
        var sp = Setor();
        var r = await LibraryResolver.ResolveAsync(sp.Client(), $"https://{Host}/sites/naoexiste/Docs", null, TestContext.Current.CancellationToken);
        Assert.Null(r.Site);
        Assert.Contains("site", r.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("")]
    [InlineData("setor/TI")]
    [InlineData("ftp://novolare.sharepoint.com/sites/setor")]
    public async Task Url_invalida_nao_consulta_a_graph(string url)
    {
        var sp = Setor();
        var r = await LibraryResolver.ResolveAsync(sp.Client(), url, null, TestContext.Current.CancellationToken);
        Assert.NotNull(r.Error);
        Assert.Empty(sp.Requests);
    }

    // ---------- configuração ----------

    static readonly SiteInfo SiteSetor = new("s1", "Setor", $"https://{Host}/sites/setor");
    static readonly GraphDrive DriveTi = new("dTI", "TI", "documentLibrary", $"https://{Host}/sites/setor/TI", 0, 0);

    [Fact]
    public void AddLibrary_grava_drive_com_nome_padrao_e_nao_duplica()
    {
        var cfg = new AppConfig();
        var (dc, added) = cfg.AddLibrary("a1", SiteSetor, DriveTi, null);
        Assert.True(added);
        Assert.Equal("Setor - TI", dc.DisplayName);
        Assert.Equal("documentLibrary", dc.Kind);
        Assert.Equal("Setor", dc.SiteName);
        Assert.Equal(DriveTi.WebUrl, dc.WebUrl);
        Assert.Equal("a1", dc.AccountId);

        var (again, addedAgain) = cfg.AddLibrary("a1", SiteSetor, DriveTi, "Outro nome");
        Assert.False(addedAgain);
        Assert.Same(dc, again);
        Assert.Single(cfg.Drives);
    }

    [Fact]
    public void AddLibrary_nome_repetido_ganha_sufixo()
    {
        var cfg = new AppConfig();
        cfg.Drives.Add(new DriveConfig { DriveId = "x", DisplayName = "Backups" });
        var (dc, _) = cfg.AddLibrary("a1", SiteSetor, DriveTi, "backups");
        Assert.Equal("backups (2)", dc.DisplayName);
    }
}
