using System.Text;
using System.Text.Json.Nodes;

namespace Tillstone.Tests;

// Passes every request on to a fake Horizon and lets a test change the JSON of its answers.
internal sealed class ChangedAnswers(HttpMessageHandler horizon, Action<string, JsonObject> change) : DelegatingHandler(horizon)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        if (request.Method != HttpMethod.Get || !response.IsSuccessStatusCode)
            return response;
        var answer = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))!.AsObject();
        change(request.RequestUri!.AbsolutePath, answer);
        response.Content = new StringContent(answer.ToJsonString(), Encoding.UTF8, "application/hal+json");
        return response;
    }
}
