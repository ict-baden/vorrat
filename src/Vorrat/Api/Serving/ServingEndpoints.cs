// SPDX-License-Identifier: MIT
using Vorrat.Core;
using Vorrat.Core.Data;
using Vorrat.Core.Serving;
using Vorrat.Hosting;
using Vorrat.Protocol;

namespace Vorrat.Api.Serving;

/// <summary>
/// Die drei SOAP-Dienste für Windows-Rechner (MS-WUSP 2.1). Jede Ablehnung ist ein SOAP-Fault mit einer Fehlerart: Einen ohne kann Windows nicht deuten und bricht mit
/// 0x80244008 ab. Nur was keine Anfrage von Windows sein kann, bekommt bloß einen Status.
/// </summary>
public sealed class ServingEndpoints : IClientEndpointModule
{
    /// <summary>Einzelne Antworten sind über 50 MB groß; auf langsamen Leitungen dauern sie länger als eine gewöhnliche Anfrage.</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);

    /// <summary>Antworten gehen in Stücken hinaus; für jedes hat der Rechner <see cref="ServingTimes.Part"/>.</summary>
    private const int PartBytes = 256 * 1024;

    /// <inheritdoc/>
    public void Map(IEndpointRouteBuilder endpoints)
    {
        Map(endpoints, "/ClientWebService/client.asmx", WindowsService.Client);
        Map(endpoints, "/ClientWebService/client.asmx/secured", WindowsService.Client); // hier fragt Windows nach Angaben zu verschlüsselten Dateien
        Map(endpoints, "/SimpleAuthWebService/SimpleAuth.asmx", WindowsService.SimpleAuth);
        Map(endpoints, "/ReportingWebService/ReportingWebService.asmx", WindowsService.Reporting);
    }

    private static void Map(IEndpointRouteBuilder endpoints, string path, WindowsService service) =>
        endpoints.MapPost(path, (HttpContext context, ServingService serving, ServingStatistics statistics, ServingTimes times, Db db, ILogger<ServingEndpoints> log) => AnswerAsync(context, service, serving, statistics, times, db, log)).WithRequestTimeout(Timeout);

    private static async Task AnswerAsync(HttpContext context, WindowsService service, ServingService serving, ServingStatistics statistics, ServingTimes times, Db db, ILogger<ServingEndpoints> log)
    {
        var headers = context.Request.Headers;
        ClientFault fault;
        try
        {
            var request = await SoapReader.ReadAsync(service, headers["SOAPAction"], context.Request.ContentType, headers.ContentEncoding, context.Request.ContentLength, context.Request.Body, ServingService.Limits, context.RequestAborted);
            var answer = await serving.AnswerAsync(request, new ClientConnection(RequestConnection.Address(context), BaseUrl(context)), context.RequestAborted);
            using (answer.Reservation)
            {
                var bytes = SoapWriter.ToBytes(answer.Response);
                statistics.Answered(bytes.Length);
                await SendAsync(context, StatusCodes.Status200OK, bytes, times.Part);
            }
            return;
        }
        catch (ProtocolException ex) when (ex.Fault is null)
        {
            log.LogDebug("Windows-Zugang: {Path} von {Address} abgewiesen: {Message}", context.Request.Path, RequestConnection.Address(context), ex.Message);
            context.Response.StatusCode = ex.HttpStatus;
            return;
        }
        catch (ProtocolException ex)
        {
            fault = ex.Fault!;
            log.LogDebug("Windows-Zugang: {Operation} von {Address} abgelehnt: {Message}", fault.Operation, RequestConnection.Address(context), ex.Message);
        }
        catch (Exception ex) when (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested && ex is not BadHttpRequestException)
        {
            var busy = db.IsUnavailable(ex) || ex is OperationCanceledException or ApiException;
            fault = new ClientFault(busy ? ClientFaultCode.ServerBusy : ClientFaultCode.InternalServerError);
            log.LogError(ex, "Windows-Zugang: {Path} von {Address} ist gescheitert (Kennung {Id}).", context.Request.Path, RequestConnection.Address(context), fault.Id);
        }
        statistics.Fault(fault.Code);
        await SendAsync(context, StatusCodes.Status500InternalServerError, SoapWriter.ToBytes(fault), times.Part); // SOAP 1.1, Abschnitt 6.2
    }

    private static async Task SendAsync(HttpContext context, int status, ReadOnlyMemory<byte> bytes, TimeSpan perPart)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = SoapWriter.ContentType;
        context.Response.ContentLength = bytes.Length;
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        try
        {
            for (var sent = 0; sent < bytes.Length; sent += PartBytes)
            {
                patience.CancelAfter(perPart);
                await context.Response.Body.WriteAsync(bytes.Slice(sent, Math.Min(PartBytes, bytes.Length - sent)), patience.Token);
            }
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            context.Abort(); // die Länge ist schon genannt; nur so erfährt der Rechner, dass etwas fehlt
        }
    }

    /// <summary>
    /// Die Adresse, unter der dieser Rechner den Server erreicht, mit seinem Namen, Protokoll und Port: Nur von ihr ist sicher, dass er dort auch die Dateien bekommt.
    /// </summary>
    private static string BaseUrl(HttpContext context)
    {
        var request = context.Request;
        var text = $"{request.Scheme}://{request.Host.ToUriComponent()}{request.PathBase.ToUriComponent()}";
        return request.Host.HasValue && Uri.TryCreate(text, UriKind.Absolute, out var url) && url.UserInfo.Length == 0 ? text : throw new ProtocolException(StatusCodes.Status400BadRequest, "Zeile Host fehlt oder ist ungültig");
    }
}
