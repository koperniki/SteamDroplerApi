using System.Net.Http;
using Newtonsoft.Json;
using Serilog;

namespace SteamDroplerApi.Worker.Logic.Auth
{
    /// <summary>
    /// Class to help align system time with the Steam server time for generating accurate TOTP codes.
    /// </summary>
    public class TimeAligner
    {
        private static readonly HttpClient HttpClient = new()
        {
            Timeout = TimeSpan.FromSeconds(15)
        };

        private static bool _aligned;
        private static int _timeDifference;

        public static long GetSteamTime()
        {
            if (!_aligned)
            {
                AlignTimeAsync().GetAwaiter().GetResult();
            }

            return Util.GetSystemUnixTime() + _timeDifference;
        }

        public static async Task<long> GetSteamTimeAsync()
        {
            if (!_aligned)
            {
                await AlignTimeAsync().ConfigureAwait(false);
            }

            return Util.GetSystemUnixTime() + _timeDifference;
        }

        public static async Task AlignTimeAsync()
        {
            var currentTime = Util.GetSystemUnixTime();
            try
            {
                using var content = new FormUrlEncodedContent([new KeyValuePair<string, string>("steamid", "0")]);
                using var response = await HttpClient.PostAsync(APIEndpoints.TWO_FACTOR_TIME_QUERY, content).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return;
                }

                var payload = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                var query = JsonConvert.DeserializeObject<TimeQuery>(payload);
                if (query?.Response != null)
                {
                    _timeDifference = (int)(query.Response.ServerTime - currentTime);
                    _aligned = true;
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Warning(ex, "Failed to align time with Steam TwoFactorService");
            }
        }

        internal class TimeQuery
        {
            [JsonProperty("response")]
            internal TimeQueryResponse? Response { get; set; }

            internal class TimeQueryResponse
            {
                [JsonProperty("server_time")]
                public long ServerTime { get; set; }
            }
        }
    }
}
