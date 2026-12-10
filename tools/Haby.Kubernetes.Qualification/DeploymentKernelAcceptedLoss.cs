using System.Net;
using System.Text.Json;

internal sealed class DeploymentKernelAcceptedLoss(bool patch = false, bool observeOnly = false) : DelegatingHandler
{
    internal int Dispatches { get; private set; }
    internal int AcceptedResponses { get; private set; }
    internal int RejectedResponses { get; private set; }
    internal string? AcceptedUid { get; private set; }
    internal DeploymentKernelK28Diagnostics.RejectedPatchStatus LastRejectedPatchStatus { get; private set; }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.Method != (patch ? HttpMethod.Patch : HttpMethod.Post)) return await base.SendAsync(request, token);
        Dispatches++; var response = await base.SendAsync(request, token);
        // Preserve explicit rejections for the client and kernel; lose only an accepted response.
        if (response.StatusCode != (patch ? HttpStatusCode.OK : HttpStatusCode.Created))
        {
            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or
                HttpStatusCode.NotFound or HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
            {
                RejectedResponses++;
                if (patch) LastRejectedPatchStatus = (DeploymentKernelK28Diagnostics.RejectedPatchStatus)(int)response.StatusCode;
            }
            return response;
        }
        AcceptedResponses++;
        if (observeOnly) return response;
        using var accepted = response;
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        AcceptedUid = json.RootElement.GetProperty("metadata"u8).GetProperty("uid"u8).GetString();
        throw new HttpRequestException("Injected accepted response loss.");
    }
}
