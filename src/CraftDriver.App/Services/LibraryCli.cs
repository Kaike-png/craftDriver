using CraftDriver.Core.Auth;
using CraftDriver.Core.Config;
using CraftDriver.Core.Graph;
using CraftDriver.Core.Ipc;

namespace CraftDriver.App.Services;

/// <summary>
/// <c>craftdriver library add &lt;url&gt;</c>: adiciona uma biblioteca do SharePoint sem a janela (servidores com
/// <c>--headless</c>). Como o <c>login</c>: com o app aberto, entrega à instância por IPC ("add-library"), que é dona do
/// config.json; sem instância, grava o config.json direto.
/// </summary>
internal static class LibraryCli
{
    internal sealed record Options(string Url, string? Account, string? Library, string? Name);

    internal const string Usage =
        "Uso: craftdriver library add <url> [--account <email>] [--library <nome>] [--name <pasta>]";

    internal static (Options? Opt, string? Error) Parse(string[] args)
    {
        if (args is not ["library", "add", ..]) return (null, Usage);
        string? url = null, account = null, library = null, name = null;
        for (var i = 2; i < args.Length; i++)
        {
            var a = args[i];
            if (!a.StartsWith("--"))
            {
                if (url != null) return (null, Usage);
                url = a;
                continue;
            }
            var eq = a.IndexOf('=');
            var key = eq < 0 ? a : a[..eq];
            string? value;
            if (eq >= 0) value = a[(eq + 1)..];
            else if (i + 1 < args.Length && !args[i + 1].StartsWith("--")) value = args[++i];
            else return (null, $"Falta o valor de {key}. {Usage}");
            switch (key)
            {
                case "--account": account = value; break;
                case "--library": library = value; break;
                case "--name": name = value; break;
                default: return (null, $"Opção desconhecida: {key}. {Usage}");
            }
        }
        return string.IsNullOrWhiteSpace(url) ? (null, Usage) : (new Options(url, account, library, name), null);
    }

    /// <summary>Texto de resultado (CLI sem instância e resposta da instância).</summary>
    internal static string Describe(DriveConfig dc, bool added, string mountPoint, string folder, bool running)
    {
        var path = Path.Combine([mountPoint, dc.DisplayName, .. folder.Split('/', StringSplitOptions.RemoveEmptyEntries)]);
        if (!added) return $"A biblioteca já está sendo sincronizada como '{dc.DisplayName}': {path}";
        return running
            ? $"Biblioteca '{dc.DisplayName}' adicionada. Aparece em instantes em: {path}"
            : $"Biblioteca '{dc.DisplayName}' adicionada. Aparece em {path} quando o CraftDriver iniciar.";
    }

    static async Task<GraphClient> DefaultClient(AppConfig cfg, AccountConfig acc)
    {
        var auth = await AuthService.CreateAsync(cfg);
        return new GraphClient((force, ct) => auth.GetTokenAsync(acc.Id, force, ct));
    }

    /// <param name="clientFactory">Testes: Graph falsa (padrão: tokens do cache do MSAL).</param>
    /// <param name="socketPath">Testes: socket da instância (padrão: <see cref="AppPaths.SocketPath"/>).</param>
    internal static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error,
        Func<AppConfig, AccountConfig, Task<GraphClient>>? clientFactory = null, string? socketPath = null)
    {
        var (opt, usage) = Parse(args);
        if (opt == null)
        {
            error.WriteLine(usage);
            return 1;
        }
        try
        {
            var cfg = AppConfig.Load();
            if (cfg.LoadWarning is { } warning) error.WriteLine("Aviso: " + warning);
            var work = cfg.Accounts.Where(a => !a.IsPersonal).ToList();
            AccountConfig acc;
            if (opt.Account is { } wanted)
            {
                var found = work.FirstOrDefault(a => a.Username.Equals(wanted.Trim(), StringComparison.OrdinalIgnoreCase) || a.Id == wanted);
                if (found == null)
                {
                    error.WriteLine($"Nenhuma conta corporativa {wanted} no CraftDriver." + AccountList(work));
                    return 1;
                }
                acc = found;
            }
            else if (work.Count == 0)
            {
                error.WriteLine("Nenhuma conta corporativa ou de estudante (Microsoft 365) conectada. Rode antes: craftdriver login --work");
                return 1;
            }
            else if (work.Count > 1)
            {
                error.WriteLine("Há mais de uma conta corporativa; escolha com --account <email>." + AccountList(work));
                return 1;
            }
            else acc = work[0];

            var client = await (clientFactory ?? DefaultClient)(cfg, acc);
            var res = await LibraryResolver.ResolveAsync(client, opt.Url, opt.Library, CancellationToken.None);
            if (res is not { Site: { } site, Drive: { } drive })
            {
                error.WriteLine(res.Error);
                if (res.Libraries.Count > 0)
                {
                    error.WriteLine("Bibliotecas do site:");
                    foreach (var l in res.Libraries) error.WriteLine($"  {l.Name}    {l.WebUrl}");
                }
                return 1;
            }

            if (res.Warning is { } warn) error.WriteLine("Aviso: " + warn);
            var req = new AddLibraryRequest(acc.Id, site, drive, opt.Name, res.FolderPath);
            var resp = await IpcClient.SendAsync(socketPath ?? AppPaths.SocketPath, "add-library", [IpcJson.Serialize(req)], TimeSpan.FromSeconds(30));
            if (resp != null)
            {
                (resp.Ok ? output : error).WriteLine(resp.Text);
                return resp.Ok ? 0 : 1;
            }

            // sem instância: relê do disco logo antes de gravar (como o login)
            var disk = AppConfig.Load();
            if (disk.ReadOnly)
            {
                error.WriteLine("A biblioteca não foi salva: " + disk.LoadWarning);
                return 1;
            }
            var (dc, added) = disk.AddLibrary(acc.Id, site, drive, opt.Name);
            if (added && !disk.Save())
            {
                error.WriteLine("A biblioteca não foi salva na configuração: " + (disk.LoadWarning ?? AppPaths.ConfigFile));
                return 1;
            }
            output.WriteLine(Describe(dc, added, disk.MountPoint, res.FolderPath, running: false));
            return 0;
        }
        catch (Exception ex)
        {
            error.WriteLine("Falha ao adicionar a biblioteca: " + (ex is GraphException or AuthRequiredException ? ex.Message : LoginErrors.ForConsole(ex)));
            return 1;
        }
    }

    static string AccountList(List<AccountConfig> work) =>
        work.Count == 0 ? "" : " Contas corporativas: " + string.Join(", ", work.Select(a => a.Username));
}
