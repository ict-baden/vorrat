// SPDX-License-Identifier: MIT
using System.Net;
using System.Text.Json.Nodes;
using Vorrat.Core;
using Vorrat.Core.Security;
using Vorrat.Core.Transfer;
using static Vorrat.Upstream.Tests.Fakes.FakeCatalog;

namespace Vorrat.Tests.Transfer;

/// <summary>Übergabe über das Netz: Herunterladen und Hochladen in Stücken, Rechte, Begleitschein, Einstellung.</summary>
public sealed class TransferApiTests
{
    [Fact]
    public async Task A_package_travels_by_download_and_upload_in_pieces()
    {
        await using var office = await TransferServer.StartAsync("Office");
        await using var plant = await TransferServer.StartAsync("Plant");
        await office.AddAsync([.. Standard()]);
        var approver = await office.Server.SignInWithAsync(Permissions.TransferExport);
        var importer = await plant.Server.SignInWithAsync(Permissions.TransferImport);

        var package = await approver.PostAsync("/transfer/exports", new { content = "all" }).Ok(HttpStatusCode.Created);
        var (id, size) = ((string)package["id"]!, (long)package["packageBytes"]!);
        var whole = await approver.GetAsync($"/transfer/packages/{id}/parts/1").Ok();
        Assert.Equal(size, whole.Bytes.Length);
        Assert.Contains((string)package["parts"]![0]!["name"]!, whole.Headers["Content-Disposition"]);
        var rest = await approver.GetAsync($"/transfer/packages/{id}/parts/1", ("Range", "bytes=100000-"), ("If-Range", whole.Headers["ETag"]));
        Assert.Equal(HttpStatusCode.PartialContent, rest.Status);
        Assert.Equal(whole.Bytes[100_000..], rest.Bytes);
        await approver.GetAsync($"/transfer/packages/{id}/parts/2").Fails(CommonErrors.NotFound);

        var key = await approver.GetAsync("/transfer/identity/file").Ok();
        var peer = await importer.PostAsync("/transfer/peers", Body(key.Bytes)).Ok();
        var fingerprint = (string)(await approver.GetAsync("/transfer").Ok())["identity"]!["fingerprint"]!;
        await importer.PostAsync($"/transfer/peers/{peer["id"]}/trust", new { fingerprint }).Ok();

        var upload = await importer.PostAsync("/transfer/uploads", new { files = new[] { new { name = "p.vorrat", size } } }).Ok(HttpStatusCode.Created);
        var file = $"/transfer/uploads/{upload["id"]}/files/0";
        await importer.PutAsync($"{file}?offset=0", Body(whole.Bytes[..70_000])).Ok();
        await importer.PostAsync("/transfer/imports", new { uploadId = (string)upload["id"]! }).Fails(TransferErrors.Incomplete);
        await importer.PutAsync($"{file}?offset=0", Body(whole.Bytes[..70_000])).Fails(CommonErrors.Changed); // zweimal geschickt
        await importer.PutAsync($"{file}?offset=80000", Body(whole.Bytes[80_000..])).Fails(CommonErrors.Changed); // Lücke
        var state = await importer.GetAsync($"/transfer/uploads/{upload["id"]}").Ok();
        Assert.Equal(70_000, (long)state["files"]![0]!["received"]!);
        await importer.PutAsync($"{file}?offset=70000", Body([.. whole.Bytes[70_000..], 1])).Fails(CommonErrors.TooLarge);
        await importer.PutAsync($"{file}?offset=70000", Body(whole.Bytes[70_000..])).Ok();

        var started = await importer.PostAsync("/transfer/imports", new { uploadId = (string)upload["id"]! }).Ok(HttpStatusCode.Created);
        Assert.Equal(TransferState.Succeeded, (await plant.FinishedAsync((string)started["id"]!)).State);
        await importer.GetAsync($"/transfer/uploads/{upload["id"]}").Fails(CommonErrors.NotFound); // eingelesen, also entbehrlich

        var note = await importer.GetAsync($"/transfer/packages/{started["id"]}/note?language=de").Ok();
        var sent = await approver.GetAsync($"/transfer/packages/{id}/note?language=de").Ok();
        Assert.Equal((string)sent["checksum"]!, (string)note["checksum"]!); // beide Scheine meinen dasselbe Paket
        Assert.Equal(("Office", fingerprint, 2), ((string)note["sender"]!["name"]!, (string)note["sender"]!["fingerprint"]!, note["updates"]!.AsArray().Count));
        Assert.Contains("(deutsch)", (string)note["updates"]![0]!["title"]!);
        Assert.Equal(3, note["signatures"]!.AsArray().Count);
    }

    [Theory]
    [InlineData("../x.vorrat")]
    [InlineData("a/b.vorrat")]
    [InlineData(".vorrat")]
    [InlineData("upload.json")]
    [InlineData("x.vorrat\0")]
    [InlineData("x.vorrat.tmp")]
    public async Task Uploads_accept_only_simple_file_names(string name)
    {
        await using var plant = await TransferServer.StartAsync("Plant");
        var importer = await plant.Server.SignInWithAsync(Permissions.TransferImport);
        var answer = await importer.PostAsync("/transfer/uploads", new { files = new[] { new { name, size = 10 } } }).Fails(CommonErrors.Invalid);
        Assert.Equal(["transfer.fileNameInvalid"], answer.FieldErrors("files[0].name"));
    }

    [Fact]
    public async Task Uploads_are_limited_in_number_and_size_and_disappear_when_abandoned()
    {
        await using var plant = await TransferServer.StartAsync("Plant");
        var importer = await plant.Server.SignInWithAsync(Permissions.TransferImport);
        await importer.PostAsync("/transfer/uploads", new { files = new[] { new { name = "p.vorrat", size = TransferFormat.MaxContent } } }).Fails(TransferErrors.FolderFull);
        var ids = new List<string>();
        for (var i = 0; i < TransferUploads.MaxOpen; i++) ids.Add((string)(await importer.PostAsync("/transfer/uploads", new { files = new[] { new { name = "p.vorrat", size = 10 } } }).Ok())["id"]!);
        await importer.PostAsync("/transfer/uploads", new { files = new[] { new { name = "p.vorrat", size = 10 } } }).Fails(CommonErrors.TooManyRequests);
        await importer.DeleteAsync($"/transfer/uploads/{ids[0]}").Ok();
        var root = Path.Combine(plant.Server.Options.DataFolder, plant.Server.Options.ContentFolder, TransferUploads.FolderName);
        Directory.SetLastWriteTimeUtc(Path.Combine(root, ids[1]), DateTime.UtcNow - TransferUploads.Abandoned - TimeSpan.FromHours(1));
        await plant.Server.RunAsync("transfer.cleanup");
        Assert.Equal(ids[2..].Order(), Directory.GetDirectories(root).Select(Path.GetFileName).Order());
    }

    [Fact]
    public async Task Exporting_and_importing_are_separate_rights()
    {
        await using var office = await TransferServer.StartAsync("Office");
        await office.AddAsync([.. Standard()]);
        await office.TrustAsync(office); // eigenes Paket wieder einlesen genügt hier
        var export = await office.ExportAsync();
        var import = await office.ImportAsync(export.Location!);
        var exporter = await office.Server.SignInWithAsync(Permissions.TransferExport);
        var importer = await office.Server.SignInWithAsync(Permissions.TransferImport);

        Assert.Equal([export.Id], Ids(await exporter.GetAsync("/transfer/packages").Ok()));
        Assert.Equal([import.Id], Ids(await importer.GetAsync("/transfer/packages").Ok()));
        await exporter.GetAsync($"/transfer/packages/{import.Id}").Fails(CommonErrors.NotFound);
        await exporter.PostAsync($"/transfer/packages/{import.Id}/cancel").Fails(CommonErrors.NotFound);
        await importer.GetAsync($"/transfer/packages/{export.Id}/parts/1").Fails(CommonErrors.Forbidden);
        await importer.PostAsync($"/transfer/packages/{export.Id}/resume").Fails(CommonErrors.Forbidden);
        await importer.PostAsync("/transfer/exports", new { }).Fails(CommonErrors.Forbidden);
        await exporter.PostAsync("/transfer/imports", new { location = export.Location }).Fails(CommonErrors.Forbidden);
        await exporter.GetAsync("/transfer/inventory").Fails(CommonErrors.Forbidden);
        var peer = (string)(await exporter.GetAsync("/transfer/peers").Ok())["items"]![0]!["id"]!;
        await exporter.PostAsync($"/transfer/peers/{peer}/trust", new { fingerprint = "1" }).Fails(CommonErrors.Forbidden);
        await exporter.PostAsync($"/transfer/peers/{peer}/revoke").Fails(CommonErrors.Forbidden);
        await importer.DeleteAsync($"/transfer/peers/{peer}?version={(int)(await importer.GetAsync($"/transfer/peers/{peer}").Ok())["version"]!}").Fails(CommonErrors.InUse);
        // Wer liest, was im Ordner liegt, muss einlesen dürfen.
        Assert.Empty((await exporter.GetAsync("/transfer/folders").Ok())["items"]![0]!["packages"]!.AsArray());
        Assert.Single((await importer.GetAsync("/transfer/folders").Ok())["items"]![0]!["packages"]!.AsArray());

        static IEnumerable<string> Ids(Answer list) => list["items"]!.AsArray().Select(i => (string)i!["id"]!);
    }

    [Fact]
    public async Task Folders_for_packages_are_full_paths_set_by_somebody_who_may_change_settings()
    {
        await using var office = await TransferServer.StartAsync("Office");
        var admin = await office.Server.SignInAsync();
        var version = (int)(await admin.GetAsync("/settings/transfer.folders").Ok())["version"]!;
        var answer = await admin.PutAsync("/settings/transfer.folders", new { version, value = new { folders = new[] { "usb" } } }).Fails(CommonErrors.Invalid);
        Assert.Contains("transfer.folderInvalid", answer.Text);
        await (await office.Server.SignInWithAsync(Permissions.TransferExport, Permissions.TransferImport)).GetAsync("/settings/transfer.folders").Fails(CommonErrors.Forbidden);
    }

    private static ByteArrayContent Body(byte[] bytes) => new(bytes) { Headers = { ContentType = new("application/octet-stream") } };
}
