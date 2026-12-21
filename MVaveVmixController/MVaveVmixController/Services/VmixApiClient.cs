using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace MVaveVmixController.Services
{
    /// <summary>
    /// Низкоуровневый клиент HTTP API vMix.
    /// Не содержит логики MIDI и не зависит от интерфейса.
    /// </summary>
    public sealed class VmixApiClient
    {
        private readonly HttpClient _http;
        private readonly Func<string> _apiUrlProvider;

        public VmixApiClient(HttpClient http, Func<string> apiUrlProvider)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            _apiUrlProvider = apiUrlProvider ?? throw new ArgumentNullException(nameof(apiUrlProvider));
        }

        public async Task<string> ExecuteAsync(
            string function,
            IReadOnlyDictionary<string, string>? parameters = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(function))
                throw new ArgumentException("Не задана функция vMix.", nameof(function));

            var query = new List<KeyValuePair<string, string>>
            {
                new("Function", function.Trim())
            };

            if (parameters != null)
            {
                foreach (var parameter in parameters)
                {
                    if (string.IsNullOrWhiteSpace(parameter.Key))
                        continue;

                    if (string.Equals(parameter.Key, "Function", StringComparison.OrdinalIgnoreCase))
                        continue;

                    query.Add(new KeyValuePair<string, string>(parameter.Key, parameter.Value ?? string.Empty));
                }
            }

            string url = BuildRequestUrl(_apiUrlProvider(), query);
            using var response = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            response.EnsureSuccessStatusCode();
            return body;
        }

        public async Task<string> GetStateAsync(CancellationToken cancellationToken = default)
        {
            string url = _apiUrlProvider();
            if (string.IsNullOrWhiteSpace(url))
                throw new InvalidOperationException("Не задан адрес vMix API.");

            using var response = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return body;
        }

        private static string BuildRequestUrl(
            string baseUrl,
            IEnumerable<KeyValuePair<string, string>> parameters)
        {
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri))
                throw new InvalidOperationException("Некорректный адрес vMix API: " + baseUrl);

            string separator = string.IsNullOrEmpty(baseUri.Query) ? "?" : "&";
            string query = string.Join("&", parameters.Select(p =>
                Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));

            return baseUri.AbsoluteUri + separator + query;
        }
    }
}
