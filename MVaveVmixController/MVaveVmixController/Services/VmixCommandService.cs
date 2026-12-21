using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MVaveVmixController.Services
{
    /// <summary>
    /// Командный слой приложения. Здесь будут собираться команды
    /// для интерфейса, MIDI-пэдов, макросов и сценариев.
    /// </summary>
    public sealed class VmixCommandService
    {
        private readonly VmixApiClient _api;

        public VmixCommandService(VmixApiClient api)
        {
            _api = api ?? throw new ArgumentNullException(nameof(api));
        }

        public Task<string> ExecuteAsync(
            string function,
            IReadOnlyDictionary<string, string>? parameters = null,
            CancellationToken cancellationToken = default)
        {
            return _api.ExecuteAsync(function, parameters, cancellationToken);
        }

        public Task<string> PreviewInputAsync(
            string inputKey,
            CancellationToken cancellationToken = default)
        {
            return ExecuteWithInputAsync("PreviewInput", inputKey, null, cancellationToken);
        }

        public Task<string> CutAsync(
            string inputKey,
            CancellationToken cancellationToken = default)
        {
            return ExecuteWithInputAsync("Cut", inputKey, null, cancellationToken);
        }

        public Task<string> FadeAsync(
            string inputKey,
            int durationMs,
            CancellationToken cancellationToken = default)
        {
            if (durationMs < 0 || durationMs > 60000)
                throw new ArgumentOutOfRangeException(nameof(durationMs), "Длительность должна быть от 0 до 60000 мс.");

            return ExecuteWithInputAsync("Fade", inputKey,
                new Dictionary<string, string> { ["Duration"] = durationMs.ToString() },
                cancellationToken);
        }

        private Task<string> ExecuteWithInputAsync(
            string function,
            string inputKey,
            IReadOnlyDictionary<string, string>? extraParameters,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(inputKey))
                throw new ArgumentException("Не выбран вход vMix.", nameof(inputKey));

            var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Input"] = inputKey
            };

            if (extraParameters != null)
            {
                foreach (var parameter in extraParameters)
                    parameters[parameter.Key] = parameter.Value;
            }

            return ExecuteAsync(function, parameters, cancellationToken);
        }
    }
}
