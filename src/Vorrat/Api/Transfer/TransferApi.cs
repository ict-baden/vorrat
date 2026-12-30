// SPDX-License-Identifier: MIT
using Vorrat.Core;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;
using Vorrat.Core.Transfer;

namespace Vorrat.Api;

/// <summary>Übergabe: signierte Pakete ausgeben und einlesen, andere Server, Bestandslisten.</summary>
internal sealed class TransferApi : IApiModule
{
    private const string FileType = "application/octet-stream";

    /// <summary>Größte Datei mit Absenderangaben oder Bestandsliste.</summary>
    private const int MaxPeerFile = 40 * 1024 * 1024;

    public void Map(IEndpointRouteBuilder api)
    {
        var transfer = api.MapGroup("/transfer").WithTags("Transfer").Require(Permissions.TransferExport, Permissions.TransferImport);
        transfer.MapGet("", async (IAccess access, TransferIdentity identity, PackageService packages, CancellationToken ct) =>
            new TransferOverview(await identity.GetAsync(access, ct), [.. packages.Sources.Select(s => new TransferSourceView(s.Name, s.Optional))])).WithSummary("Identity of this server as a sender, and what a package can carry besides updates");
        transfer.MapGet("/identity/file", async (HttpContext context, IAccess access, TransferIdentity identity, CancellationToken ct) => File(context, await identity.CardAsync(access, ct))).WithSummary("Download the public key of this server as a file for another server");
        transfer.MapGet("/folders", async (IAccess access, TransferFolders folders, CancellationToken ct) => new ItemList<TransferFolder>(await folders.ListAsync(access, ct))).WithSummary("Folders on the server for packages, with free space and packages found there");
        transfer.MapGet("/inventory", async (HttpContext context, IAccess access, PeerService peers, CancellationToken ct) => File(context, await peers.InventoryAsync(access, ct)))
            .Require(Permissions.TransferImport).WithSummary("Download the list of what this server has, for the server that creates the packages");

        MapPeers(transfer.MapGroup("/peers"));
        MapExports(api.MapGroup("/transfer/exports").WithTags("Transfer").Require(Permissions.TransferExport));
        MapImports(api.MapGroup("/transfer").WithTags("Transfer").Require(Permissions.TransferImport));
        MapPackages(transfer.MapGroup("/packages"));
    }

    private static void MapPeers(RouteGroupBuilder peers)
    {
        peers.MapGet("", async (IAccess access, PeerService service, CancellationToken ct) => new ItemList<TransferPeer>(await service.ListAsync(access, ct))).WithSummary("List other servers");
        peers.MapPost("", async (HttpContext context, IAccess access, PeerService service, CancellationToken ct) =>
        {
            var peer = await service.AddAsync(access, await BodyAsync(context, ct), ct);
            return Versions.Ok(context, peer, peer.Version);
        }).LargeBody().Accepts<byte[]>(FileType).WithSummary("Add another server by its key file or take over its inventory; the body is the file");
        peers.MapGet("/{id}", async (string id, HttpContext context, IAccess access, PeerService service, CancellationToken ct) =>
        {
            var peer = await service.GetAsync(access, id, ct);
            return Versions.Ok(context, peer, peer.Version);
        }).WithSummary("Get another server");
        peers.MapPatch("/{id}", async (string id, TransferPeerUpdate input, HttpContext context, IAccess access, PeerService service, CancellationToken ct) =>
        {
            var peer = await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct);
            return Versions.Ok(context, peer, peer.Version);
        }).WithSummary("Rename another server or accept its approvals without asking");
        peers.MapPost("/{id}/trust", (string id, TrustInput input, IAccess access, PeerService service, CancellationToken ct) => service.TrustAsync(access, id, input, ct)).WithSummary("Confirm a sender after comparing the fingerprint");
        peers.MapPost("/{id}/revoke", (string id, IAccess access, PeerService service, CancellationToken ct) => service.RevokeAsync(access, id, ct)).WithSummary("Stop trusting a sender");
        peers.MapDelete("/{id}", async (string id, HttpContext context, IAccess access, PeerService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, Versions.Required(context), ct);
            return TypedResults.NoContent();
        }).WithSummary("Remove another server that is not trusted any more");
    }

    private static void MapExports(RouteGroupBuilder exports)
    {
        exports.MapPost("/estimate", (ExportInput input, IAccess access, ExportService service, CancellationToken ct) => service.EstimateAsync(access, input, ct)).WithSummary("Contents and size of a package before creating it");
        exports.MapPost("", async (ExportInput input, IAccess access, ExportService service, CancellationToken ct) =>
        {
            var package = await service.StartAsync(access, input, ct);
            return TypedResults.Created($"/api/v1/transfer/packages/{package.Id}", package);
        }).WithSummary("Create a package, written to a folder in the background or ready for download");
    }

    private static void MapImports(RouteGroupBuilder imports)
    {
        imports.MapPost("/imports/inspect", (ImportInput input, IAccess access, ImportService service, CancellationToken ct) => service.InspectAsync(access, input, ct)).WithSummary("Read the signed list of a package and say what stands in the way");
        imports.MapPost("/imports", async (ImportInput input, IAccess access, ImportService service, CancellationToken ct) =>
        {
            var package = await service.StartAsync(access, input, ct);
            return TypedResults.Created($"/api/v1/transfer/packages/{package.Id}", package);
        }).WithSummary("Verify and import a package in the background");

        var uploads = imports.MapGroup("/uploads");
        uploads.MapPost("", (UploadInput input, IAccess access, TransferUploads service) =>
        {
            var upload = service.Create(access, input);
            return TypedResults.Created($"/api/v1/transfer/uploads/{upload.Id}", upload);
        }).WithSummary("Announce the files of a package to upload");
        uploads.MapGet("/{id}", (string id, IAccess access, TransferUploads service) => service.Get(access, id)).WithSummary("How much of an upload has arrived");
        uploads.MapPut("/{id}/files/{index}", async (string id, string index, string? offset, HttpContext context, IAccess access, TransferUploads service, CancellationToken ct) =>
            await service.AppendAsync(access, id, (int)Number(index, "index", int.MaxValue), Number(offset, "offset", long.MaxValue), context.Request.Body, ct))
            .LargeBody().Accepts<byte[]>(FileType).WithSummary("Append a piece to a file; ?offset= is the number of bytes that have already arrived");
        uploads.MapDelete("/{id}", (string id, IAccess access, TransferUploads service) =>
        {
            service.Delete(access, id);
            return TypedResults.NoContent();
        }).WithSummary("Discard an upload");
    }

    private static void MapPackages(RouteGroupBuilder packages)
    {
        packages.MapGet("", (IAccess access, PackageService service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct)).WithSummary("List created and imported packages, newest first");
        packages.MapGet("/{id}", (string id, IAccess access, PackageService service, CancellationToken ct) => service.GetAsync(access, id, ct)).WithSummary("Get a package with its progress and files");
        packages.MapGet("/{id}/note", async (string id, HttpContext context, IAccess access, PackageService service, ISettings settings, CancellationToken ct) =>
            await service.NoteAsync(access, id, await ExportStream.LanguageAsync(context, settings), ct)).WithSummary("Data for the accompanying note to print and sign");
        packages.MapGet("/{id}/parts/{number}", async (string id, string number, HttpContext context, IAccess access, ExportService service, CancellationToken ct) =>
        {
            var part = (int)Number(number, "number", int.MaxValue);
            var (name, content) = await service.OpenPartAsync(access, id, part, ct);
            ExportStream.SetAttachment(context, name);
            // Der Inhalt steht mit dem Anlegen fest; die Marke erlaubt es, abgerissene Downloads fortzusetzen.
            return TypedResults.Stream(content, FileType, entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue($"\"{id}-{part}\""), enableRangeProcessing: true);
        }).Produces<byte[]>(200, FileType).WithSummary("Download a part of a package; ranges are supported");
        packages.MapPost("/{id}/cancel", async (string id, IAccess access, PackageService service, ExportService exports, ImportService imports, CancellationToken ct) =>
            (await service.GetAsync(access, id, ct)).Direction == TransferDirection.Export ? await exports.CancelAsync(access, id, ct) : await imports.CancelAsync(access, id, ct)).WithSummary("Cancel creating or importing a package");
        packages.MapPost("/{id}/resume", (string id, IAccess access, ExportService service, CancellationToken ct) => service.ResumeAsync(access, id, ct)).Require(Permissions.TransferExport).WithSummary("Continue writing an interrupted package");
        packages.MapGet("/{id}/suggestions", async (string id, IAccess access, PackageService service, CancellationToken ct) => new ItemList<PackageSuggestion>(await service.SuggestionsAsync(access, id, ct))).WithSummary("Approvals and other contents of an imported package");
        packages.MapPost("/{id}/suggestions/{source}/apply", async (string id, string source, IAccess access, PackageService service, CancellationToken ct) =>
            new TransferNotes(await service.ApplyAsync(access, id, source, ct))).Require(Permissions.TransferImport).WithSummary("Take over a suggestion");
    }

    private static IResult File(HttpContext context, (string Name, byte[] Bytes) file)
    {
        ExportStream.SetAttachment(context, file.Name);
        return TypedResults.Bytes(file.Bytes, FileType);
    }

    private static long Number(string? text, string name, long max) =>
        long.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value) && value <= max ? value : throw ListRequest.BadParameter(name);

    private static async Task<byte[]> BodyAsync(HttpContext context, CancellationToken ct)
    {
        var bytes = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await context.Request.Body.ReadAsync(buffer, ct)) > 0)
        {
            if (bytes.Length + read > MaxPeerFile) throw CommonErrors.TooLarge.Error();
            bytes.Write(buffer, 0, read);
        }
        return bytes.ToArray();
    }
}

/// <summary>Angaben für die Seite der Übergabe.</summary>
internal sealed record TransferOverview(TransferIdentityView Identity, IReadOnlyList<TransferSourceView> Sources);

/// <summary>Weiterer Inhalt eines Pakets. Text: <c>transfer.source.&lt;Name&gt;</c>.</summary>
internal sealed record TransferSourceView(string Name, bool Optional);

/// <summary>Hinweise nach dem Übernehmen.</summary>
internal sealed record TransferNotes(IReadOnlyList<LocalizedText> Notes);
