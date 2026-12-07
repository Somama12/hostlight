using System.Security.Cryptography;
using Google.Protobuf;
using Grpc.Core;
using Hostlight.ControlPlane;
using Hostlight.Domain;
using Hostlight.Storage.ClickHouse;
using OpenTelemetry.Proto.Collector.Logs.V1;

namespace Hostlight.Ingestion;

/// <summary>OTLP/gRPC logs receiver (port 4317).</summary>
public sealed class OtlpGrpcLogsService(AgentAuthenticator auth, LogsIngestor ingestor) : LogsService.LogsServiceBase
{
    public override async Task<ExportLogsServiceResponse> Export(ExportLogsServiceRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        IngestPrincipal? principal;
        try
        {
            principal = await auth.AuthenticateAsync(context.RequestHeaders.GetValue("authorization"), context.CancellationToken).ConfigureAwait(false);
        }
        catch (CredentialStoreUnavailableException)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "The server cannot check credentials right now; retry later."));
        }
        if (principal is null)
        {
            throw new RpcException(new Status(StatusCode.Unauthenticated, "A valid agent key is required (authorization: Bearer ...)."));
        }
        var token = $"{principal.Id:N}-sha256-{Convert.ToHexStringLower(SHA256.HashData(request.ToByteArray()))}";
        IngestResult result;
        try
        {
            result = await ingestor.IngestAsync(principal, request, token, context.CancellationToken).ConfigureAwait(false);
        }
        catch (PayloadTooLargeException ex)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, ex.Message));
        }
        catch (ClickHouseUnavailableException)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "Telemetry storage is temporarily unavailable; retry later."));
        }
        var response = new ExportLogsServiceResponse();
        if (result.Rejected > 0)
        {
            response.PartialSuccess = new ExportLogsPartialSuccess { RejectedLogRecords = result.Rejected, ErrorMessage = result.RejectionMessage ?? "" };
        }
        return response;
    }
}
