using System.Net;

namespace CraftDriver.Core.Graph;

/// <param name="Site">Site encontrado (null se nenhum).</param>
/// <param name="Drive">Biblioteca escolhida (null se não deu para decidir: ver <paramref name="Error"/>).</param>
/// <param name="FolderPath">Pasta dentro da biblioteca indicada pela URL ("" = raiz), com "/" e sem codificação.</param>
/// <param name="Libraries">Bibliotecas do site (para listar quando é preciso escolher).</param>
/// <param name="Error">Mensagem para o usuário quando <paramref name="Drive"/> é null.</param>
/// <param name="Warning">Biblioteca achada, mas a pasta da URL não existe nela (com pastas de nome parecido).</param>
public sealed record LibraryResolution(SiteInfo? Site, GraphDrive? Drive, string FolderPath, IReadOnlyList<GraphDrive> Libraries, string? Error,
    string? Warning = null);

/// <summary>
/// Da URL colada pelo usuário para site + biblioteca + pasta (<c>craftdriver library add</c>). Aceita o endereço do
/// site, da biblioteca, de uma pasta dentro dela e o que o navegador mostra (<c>…/Forms/AllItems.aspx?id=/sites/…</c>).
/// </summary>
public static class LibraryResolver
{
    public static async Task<LibraryResolution> ResolveAsync(GraphClient client, string url, string? library, CancellationToken ct)
    {
        if (ParseUrl(url) is not var (host, segments))
            return Fail("Endereço inválido. Use a URL completa, ex.: https://empresa.sharepoint.com/sites/Financeiro");

        // site mais profundo primeiro (subsites); um caminho que não é site dá 404 e encurta
        var (site, siteDepth) = await FindSiteAsync(client, host, segments, ct);
        if (site == null)
            return Fail($"Nenhum site do SharePoint encontrado em {url.Trim()} (confira o endereço e se a conta tem acesso).");

        var libs = (await client.GetSiteDrivesAsync(site.Id, ct)).Where(d => d.DriveType == "documentLibrary").ToList();
        if (libs.Count == 0)
            return new(site, null, "", libs, $"O site {site.DisplayName} não tem bibliotecas de documentos acessíveis.");

        if (!string.IsNullOrWhiteSpace(library))
        {
            var byName = libs.FirstOrDefault(l => l.Name.Equals(library.Trim(), StringComparison.OrdinalIgnoreCase));
            if (byName == null)
                return new(site, null, "", libs, $"O site {site.DisplayName} não tem a biblioteca \"{library.Trim()}\".");
            return await FoundAsync(client, site, byName, FolderUnder(byName, segments) ?? "", libs, ct);
        }

        // biblioteca cujo endereço é o começo do da URL (a mais longa, em limite de pasta)
        var best = libs.Select(l => (Lib: l, Folder: FolderUnder(l, segments), Len: LibSegments(l)?.Length ?? 0))
            .Where(x => x.Folder != null)
            .OrderByDescending(x => x.Len)
            .FirstOrDefault();
        if (best.Lib != null) return await FoundAsync(client, site, best.Lib, best.Folder!, libs, ct);

        if (segments.Length == siteDepth)
        {
            if (libs.Count == 1) return new(site, libs[0], "", libs, null);
            return new(site, null, "", libs,
                $"O site {site.DisplayName} tem {libs.Count} bibliotecas; escolha uma com --library \"<nome>\".");
        }
        return new(site, null, "", libs,
            $"Nenhuma biblioteca de {site.DisplayName} corresponde a /{string.Join('/', segments.Skip(siteDepth))}; " +
            "escolha uma com --library \"<nome>\".");

        LibraryResolution Fail(string msg) => new(null, null, "", [], msg);
    }

    static async Task<LibraryResolution> FoundAsync(GraphClient client, SiteInfo site, GraphDrive lib, string folder, List<GraphDrive> libs,
        CancellationToken ct) =>
        new(site, lib, folder, libs, null, folder.Length == 0 ? null : await MissingFolderWarningAsync(client, lib, folder, ct));

    /// <summary>
    /// Confere a pasta da URL, nível a nível. Só aviso: a biblioteca serve do mesmo jeito, e uma falha da conferência
    /// (rede, permissão) não impede adicionar.
    /// </summary>
    static async Task<string?> MissingFolderWarningAsync(GraphClient client, GraphDrive lib, string folder, CancellationToken ct)
    {
        try
        {
            var parent = (await client.GetRootAsync(lib.Id, ct)).Id;
            var done = new List<string>();
            foreach (var name in folder.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                var child = await client.GetChildByNameAsync(lib.Id, parent, name, ct);
                if (child is not { IsFolder: true })
                {
                    var siblings = (await client.GetChildrenAsync(lib.Id, parent, null, ct)).Items
                        .Where(i => i.IsFolder && Simplify(i.Name) == Simplify(name)).Select(i => i.Name).ToList();
                    var where = string.Join('/', done.Append(name));
                    return $"A pasta \"{where}\" não existe na biblioteca {lib.Name}." +
                           (siblings.Count > 0 ? $" Pasta parecida: {string.Join(", ", siblings.Select(s => $"\"{string.Join('/', done.Append(s))}\""))}." : "");
                }
                done.Add(child.Name);
                parent = child.Id;
            }
            return null;
        }
        catch (Exception e) when (e is GraphException or HttpRequestException) { return null; }
    }

    /// <summary>Nome para comparar "parecidos": sem espaços, traços, sublinhados e maiúsculas.</summary>
    static string Simplify(string name) =>
        new(name.Where(ch => !char.IsWhiteSpace(ch) && ch is not ('-' or '_' or '.')).Select(char.ToLowerInvariant).ToArray());

    static async Task<(SiteInfo? Site, int Depth)> FindSiteAsync(GraphClient client, string host, string[] segments, CancellationToken ct)
    {
        // só /sites/X e /teams/X (e subsites abaixo deles) são sites; fora disso, o site raiz
        var minDepth = segments.Length >= 2 && segments[0].ToLowerInvariant() is "sites" or "teams" ? 2 : 0;
        for (var depth = segments.Length; depth >= minDepth; depth--)
        {
            if (depth == 1) continue;
            var path = string.Join('/', segments.Take(depth).Select(Uri.EscapeDataString));
            try
            {
                if (await client.GetSiteByUrlAsync($"https://{host}/{path}", ct) is { } site) return (site, depth);
            }
            catch (GraphException e) when (e.Status == HttpStatusCode.Forbidden) { /* subsite sem acesso: tenta o pai */ }
            if (depth == minDepth) break;
        }
        return (null, 0);
    }

    /// <summary>Pasta da URL dentro da biblioteca ("" = raiz); null se a URL não está nela.</summary>
    static string? FolderUnder(GraphDrive lib, string[] segments)
    {
        if (LibSegments(lib) is not { Length: > 0 } ls || segments.Length < ls.Length) return null;
        for (var i = 0; i < ls.Length; i++)
            if (!ls[i].Equals(segments[i], StringComparison.OrdinalIgnoreCase)) return null;
        return string.Join('/', segments.Skip(ls.Length));
    }

    static string[]? LibSegments(GraphDrive lib) =>
        lib.WebUrl != null && Uri.TryCreate(lib.WebUrl, UriKind.Absolute, out var u) ? Split(Uri.UnescapeDataString(u.AbsolutePath)) : null;

    static string[] Split(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Host e segmentos do caminho (sem codificação), já sem a página do navegador.</summary>
    internal static (string Host, string[] Segments)? ParseUrl(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http") || u.Host.Length == 0)
            return null;
        var path = Uri.UnescapeDataString(u.AbsolutePath);
        // navegador: …/Forms/AllItems.aspx?id=/sites/x/Biblioteca/Pasta — o id é a pasta aberta
        var id = QueryValue(u.Query, "id") ?? QueryValue(u.Query, "RootFolder");
        if (!string.IsNullOrEmpty(id) && id.StartsWith('/')) path = id;
        var segs = Split(path).ToList();
        var forms = segs.FindIndex(s => s.Equals("Forms", StringComparison.OrdinalIgnoreCase));
        if (forms >= 0) segs.RemoveRange(forms, segs.Count - forms);
        else if (segs.Count > 0 && segs[^1].EndsWith(".aspx", StringComparison.OrdinalIgnoreCase)) segs.RemoveAt(segs.Count - 1);
        // páginas do site (SitePages/_layouts) apontam para o site, não para uma biblioteca
        var page = segs.FindIndex(s => s.Equals("_layouts", StringComparison.OrdinalIgnoreCase) || s.Equals("SitePages", StringComparison.OrdinalIgnoreCase));
        if (page >= 0) segs.RemoveRange(page, segs.Count - page);
        return (u.Host, segs.ToArray());
    }

    static string? QueryValue(string query, string name)
    {
        foreach (var part in query.TrimStart('?').Split('&'))
        {
            var eq = part.IndexOf('=');
            if (eq > 0 && part[..eq].Equals(name, StringComparison.OrdinalIgnoreCase))
                return Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
        }
        return null;
    }
}
