using RaspberryPhoto.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace RaspberryPhoto.Infrastructure
{
    public sealed class CombainGeolocationClient
    {
        private readonly HttpClient _http;
        private readonly string _apiKey = "df09b8f1e5af70e72a41";

        public CombainGeolocationClient(HttpClient http, string apiKey)
        {
            _http = http;
            _apiKey = apiKey;
        }

        public async Task<GpsFix?> LocateByCellsAsync(CellSnapshot snap, CancellationToken ct = default)
        {
            // Combain endpoint v2
            var url = $"https://apiv2.combain.com?key={_apiKey}&id=1";

            var towers = new List<CombainCellTower>();

            towers.Add(ToCombainTower(snap.Serving, serving: true));

            foreach (var n in snap.Neighbors.Take(6))
                towers.Add(ToCombainTower(n, serving: false));

            var req = new CombainRequest
            {
                RadioType = "gsm",
                CellTowers = towers
            };

            using var resp = await _http.PostAsJsonAsync(url, req, ct);
            resp.EnsureSuccessStatusCode();

            var data = await resp.Content.ReadFromJsonAsync<CombainResponse>(cancellationToken: ct);
            if (data?.Location == null) return null;

            return new GpsFix(data.Location.Lat, data.Location.Lng, DateTime.UtcNow);
        }

        private static CombainCellTower ToCombainTower(CellTower t, bool serving)
        {
            return new CombainCellTower
            {
                MobileCountryCode = t.Mcc,
                MobileNetworkCode = t.Mnc,
                LocationAreaCode = t.Lac,
                CellId = t.Cid,
                Serving = serving ? 1 : 0,
                SignalStrength = t.RxLev.HasValue ? RxLevToDbm(t.RxLev.Value) : null
            };
        }

        // RXLEV(0..63) -> dBm approx
        private static int RxLevToDbm(int rxlev)
        {
            if (rxlev < 0) rxlev = 0;
            if (rxlev > 63) rxlev = 63;
            return -113 + 2 * rxlev;
        }

        private sealed class CombainRequest
        {
            [JsonPropertyName("radioType")]
            public string? RadioType { get; set; }

            [JsonPropertyName("cellTowers")]
            public List<CombainCellTower> CellTowers { get; set; } = new();
        }

        private sealed class CombainCellTower
        {
            [JsonPropertyName("mobileCountryCode")]
            public int MobileCountryCode { get; set; }

            [JsonPropertyName("mobileNetworkCode")]
            public int MobileNetworkCode { get; set; }

            [JsonPropertyName("locationAreaCode")]
            public int LocationAreaCode { get; set; }

            [JsonPropertyName("cellId")]
            public int CellId { get; set; }

            // 0/1 (Combain: если не указать — первый считается serving)
            [JsonPropertyName("serving")]
            public int? Serving { get; set; }

            // dBm
            [JsonPropertyName("signalStrength")]
            public int? SignalStrength { get; set; }
        }

        private sealed class CombainResponse
        {
            [JsonPropertyName("location")]
            public CombainLocation? Location { get; set; }

            [JsonPropertyName("accuracy")]
            public double? Accuracy { get; set; }
        }

        private sealed class CombainLocation
        {
            [JsonPropertyName("lat")]
            public double Lat { get; set; }

            [JsonPropertyName("lng")]
            public double Lng { get; set; }
        }
    }
}
