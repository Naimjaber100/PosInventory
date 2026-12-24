using System.Net;
using System.Net.Http.Json;

namespace Inventory.Sync
{
    public enum SyncFailure
    {
        /// <summary>No internet, the API does not answer: try again at the next cycle.</summary>
        Network,
        /// <summary>The API had an error: try again at the next cycle.</summary>
        Server,
        /// <summary>The API refused the batch as wrong: try again at the next cycle, someone must look at the error.</summary>
        BadRequest,
        /// <summary>The branch key is refused.</summary>
        KeyRefused,
        /// <summary>Not this branch's database, or an old backup was restored (see SyncContracts).</summary>
        Conflict,
    }

    public sealed class SyncApiException(SyncFailure kind, string message) : Exception(message)
    {
        public SyncFailure Kind => kind;
    }

    /// <summary>Sends one batch to the online API.</summary>
    internal sealed class SyncApiClient
    {
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

        public async Task<SyncBatchResponse> SendAsync(string apiUrl, string apiKey, SyncBatchRequest batch, CancellationToken ct)
        {
            var url = new Uri(new Uri(apiUrl.TrimEnd('/') + "/"), SyncProtocol.BatchPath);
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = JsonContent.Create(batch, options: SyncProtocol.Json),
            };
            request.Headers.Add(SyncProtocol.KeyHeader, apiKey);

            HttpResponseMessage response;
            try
            {
                response = await Http.SendAsync(request, ct);
            }
            catch (HttpRequestException e)
            {
                throw new SyncApiException(SyncFailure.Network, $"The online server cannot be reached ({e.Message}).");
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new SyncApiException(SyncFailure.Network, "The online server did not answer within 60 seconds.");
            }

            using (response)
            {
                if (response.IsSuccessStatusCode)
                {
                    try
                    {
                        return await response.Content.ReadFromJsonAsync<SyncBatchResponse>(SyncProtocol.Json, ct)
                               ?? throw new SyncApiException(SyncFailure.Server, "The online server gave an empty answer.");
                    }
                    catch (System.Text.Json.JsonException)
                    {
                        throw new SyncApiException(SyncFailure.Server, "The online server's answer cannot be read (is Sync:ApiUrl right?).");
                    }
                }

                var body = await response.Content.ReadAsStringAsync(ct);
                if (body.Length > 300) body = body[..300] + "...";
                var detail = string.IsNullOrWhiteSpace(body) ? $"HTTP {(int)response.StatusCode}" : body.Trim();

                throw response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                        new SyncApiException(SyncFailure.KeyRefused, $"The online server refused the branch key (Sync:ApiKey): {detail}"),
                    HttpStatusCode.Conflict =>
                        new SyncApiException(SyncFailure.Conflict, $"Sync stopped: {detail}"),
                    HttpStatusCode.BadRequest =>
                        new SyncApiException(SyncFailure.BadRequest, $"The online server refused the batch: {detail}"),
                    _ =>
                        new SyncApiException(SyncFailure.Server, $"The online server had an error: {detail}"),
                };
            }
        }
    }
}
