using System.Net.Http;
using System.Text;
using System.Text.Json;
using NeroVPN.Models;

namespace NeroVPN.Services;

public sealed class ServerCatalog
{
    private static readonly HttpClient Client = new()
    {
        Timeout = TimeSpan.FromSeconds(12)
    };

    private static readonly string[] GoFlyDomains =
    [
        "booeuu.com",
        "booiuu.com",
        "booquu.com",
        "boowuu.com",
        "loc.tempoproxy.com"
    ];

    public async Task<IReadOnlyList<VpnServer>> LoadAsync(CancellationToken cancellationToken = default)
    {
        var goFlyTask = LoadGoFlyServersAsync(cancellationToken);
        var vivaTask = LoadVivaServersAsync(cancellationToken);
        var veePnTask = LoadVeePnServersAsync(cancellationToken);

        var servers = new List<VpnServer>();
        servers.AddRange(LoadSpeedTopServers());
        servers.AddRange(await goFlyTask);
        servers.AddRange(await vivaTask);
        servers.AddRange(await veePnTask);

        return servers
            .GroupBy(server => $"{server.Source}:{server.Id}", StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(server => server.Group)
            .ThenBy(server => server.Source)
            .ThenBy(server => server.Country)
            .ThenBy(server => server.City)
            .ThenBy(server => server.Name)
            .ToList();
    }

    private static async Task<IReadOnlyList<VpnServer>> LoadGoFlyServersAsync(CancellationToken cancellationToken)
    {
        foreach (var domain in GoFlyDomains)
        {
            foreach (var path in new[] { "/gofly/listX", "/gofly/list" })
            {
                try
                {
                    var json = await Client.GetStringAsync($"https://{domain}{path}", cancellationToken);
                    var servers = ParseGoFlyServers(json, domain);

                    if (servers.Count > 0)
                    {
                        return servers;
                    }
                }
                catch
                {
                    // Try the next mirror.
                }
            }
        }

        return
        [
            new()
            {
                Id = "gofly-catalog-fallback",
                Source = "GoFly",
                Group = "GoFly",
                Name = "GoFly catalog",
                Country = "Catalog",
                Code = "gf",
                Endpoint = GoFlyDomains[0],
                Protocol = "GoFly encrypted catalog",
                IsConnectableCandidate = false
            }
        ];
    }

    private static List<VpnServer> ParseGoFlyServers(string json, string catalogDomain)
    {
        using var document = JsonDocument.Parse(json);

        if (!document.RootElement.TryGetProperty("links", out var links) || links.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var servers = new List<VpnServer>();

        foreach (var linkGroup in links.EnumerateArray())
        {
            var country = GetString(linkGroup, "country", "GoFly");
            var flag = GetString(linkGroup, "flag", "gf");

            if (!linkGroup.TryGetProperty("records", out var records) || records.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var index = 1;
            foreach (var record in records.EnumerateArray())
            {
                var id = GetString(record, "id", $"gofly-{country}-{index}");
                var encrypted = GetString(record, "encryptionGoFlyLink", "");

                servers.Add(new VpnServer
                {
                    Id = id,
                    Source = "GoFly",
                    Group = "GoFly",
                    Name = $"{country} {index}",
                    Country = country,
                    Code = flag,
                    Endpoint = catalogDomain,
                    Protocol = "GoFly encrypted",
                    Payload = encrypted,
                    IsConnectableCandidate = false
                });

                index++;
            }
        }

        return servers;
    }

    private static IReadOnlyList<VpnServer> LoadSpeedTopServers()
    {
        var primaryRouter = new Uri("https://64.227.126.167:443");
        var fallbackRouter = new Uri("http://64.227.126.167:3030");

        return
        [
            CreateSpeedTop("speedtop-auto", "Auto Location", "Auto", "", "auto_ln", "auto_ln", primaryRouter),
            CreateSpeedTop("speedtop-canada-montreal", "Montreal", "Canada", "Montreal", "ca", "ca", primaryRouter),
            CreateSpeedTop("speedtop-germany-frankfurt", "Frankfurt", "Germany", "Frankfurt", "de", "de", primaryRouter),
            CreateSpeedTop("speedtop-japan-osaka", "Osaka", "Japan", "Osaka", "jp", "jp", primaryRouter),
            CreateSpeedTop("speedtop-france-paris", "Paris", "France", "Paris", "fr", "fr", primaryRouter),
            CreateSpeedTop("speedtop-singapore-jurong", "Jurong", "Singapore", "Jurong", "sg", "sg", primaryRouter),
            CreateSpeedTop("speedtop-us-boardman", "Boardman", "United States", "Boardman", "us", "us", primaryRouter),
            CreateSpeedTop("speedtop-router-http", "HTTP router fallback", "Router", "", "st", "de,ca", fallbackRouter)
        ];
    }

    private static VpnServer CreateSpeedTop(
        string id,
        string name,
        string country,
        string city,
        string code,
        string nodeCode,
        Uri router)
    {
        return new VpnServer
        {
            Id = id,
            Source = "SpeedTop",
            Group = "External",
            Name = name,
            Country = country,
            City = city,
            Code = code,
            Endpoint = router.Host,
            Port = router.Port,
            Protocol = router.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
                ? "SpeedTop VPNSocks HTTPS router"
                : "SpeedTop VPNSocks HTTP router",
            Payload = JsonSerializer.Serialize(new
            {
                router = router.ToString(),
                sni = router.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? "www.baidu.com" : "",
                route = new
                {
                    v = "2",
                    nodes = new[] { new { g = nodeCode, i = 0 } },
                    paths = Array.Empty<object>()
                }
            }),
            IsConnectableCandidate = false
        };
    }

    private static async Task<IReadOnlyList<VpnServer>> LoadVivaServersAsync(CancellationToken cancellationToken)
    {
        var servers = new List<VpnServer>
        {
            new()
            {
                Id = "viva-native-catalog",
                Source = "Viva",
                Group = "External",
                Name = "Viva Auto Location",
                Country = "Auto Location",
                Code = "vv",
                Endpoint = "vivavpn.pro",
                Protocol = "Viva V2Ray auto discovery",
                Payload = JsonSerializer.Serialize(new
                {
                    url = "https://vivavpn.pro/v1/go",
                    method = "Libv2ray.getServers",
                    request = new
                    {
                        type = "servers",
                        data = new
                        {
                            session = "random UUID from AngApplication.d",
                            version = 24
                        }
                    },
                    note = "The APK populates server cache inside Android libgojni.so; direct HTTP probes time out without the native wrapper."
                }),
                IsConnectableCandidate = false
            }
        };

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));

            using var request = new HttpRequestMessage(HttpMethod.Post, "https://vivavpn.pro/v1/go");
            var body = JsonSerializer.Serialize(new
            {
                type = "servers",
                data = new
                {
                    session = Guid.NewGuid().ToString(),
                    version = 24
                }
            });

            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            request.Headers.TryAddWithoutValidation("User-Agent", "okhttp/4.12.0");

            using var response = await Client.SendAsync(request, timeout.Token);
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync(timeout.Token);
            servers.AddRange(ParseVivaHints(json));
        }
        catch
        {
            // The APK delegates this request through its native lib; keep the embedded template as a usable hint.
        }

        return servers;
    }

    private static async Task<IReadOnlyList<VpnServer>> LoadVeePnServersAsync(CancellationToken cancellationToken)
    {
        try
        {
            var launch = await LaunchVeePnAsync(cancellationToken);
            var locations = await LoadVeePnLocationsAsync(launch.AccessToken, cancellationToken);
            var servers = new List<VpnServer>();
            var selectedLocations = locations
                .OrderBy(VeePnPriority)
                .ThenBy(location => location.Country)
                .ThenBy(location => location.Name)
                .Take(8)
                .ToList();

            var regionTasks = selectedLocations.Select(async location =>
            {
                try
                {
                    return await LoadVeePnRegionServersAsync(launch.AccessToken, location, cancellationToken);
                }
                catch
                {
                    return [];
                }
            });

            servers.AddRange((await Task.WhenAll(regionTasks)).SelectMany(regionServers => regionServers));

            if (servers.Count > 0)
            {
                return servers;
            }

            return locations
                .Take(24)
                .Select(CreateVeePnLocationHint)
                .ToList();
        }
        catch
        {
            return LoadVeePnFallbackServers();
        }
    }

    private static async Task<VeePnLaunch> LaunchVeePnAsync(CancellationToken cancellationToken)
    {
        var body = JsonSerializer.Serialize(new
        {
            udid = Guid.NewGuid().ToString(),
            appVersion = "3.8.3",
            platform = "chrome",
            platformVersion = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36",
            timeZone = TimeZoneInfo.Local.Id,
            deviceName = "Chrome 126.0.0.0"
        });

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://antpeak.com/api/launch/");
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");

        using var response = await Client.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        using var document = JsonDocument.Parse(json);
        var data = document.RootElement.GetProperty("data");
        var token = data.GetProperty("accessToken").GetString();

        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException("VeePN launch did not return an access token.");
        }

        return new VeePnLaunch(token);
    }

    private static async Task<IReadOnlyList<VeePnLocation>> LoadVeePnLocationsAsync(
        string token,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://antpeak.com/api/v2/location/");
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");

        using var response = await Client.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        using var document = JsonDocument.Parse(json);
        var data = document.RootElement.GetProperty("data");
        var countries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (data.TryGetProperty("countries", out var countryArray) && countryArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var country in countryArray.EnumerateArray())
            {
                var code = FirstString(country, "code");
                var name = FirstString(country, "name");

                if (!string.IsNullOrWhiteSpace(code) && !string.IsNullOrWhiteSpace(name))
                {
                    countries[code] = name;
                }
            }
        }

        if (!data.TryGetProperty("locations", out var locations) || locations.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<VeePnLocation>();

        foreach (var location in locations.EnumerateArray())
        {
            var type = FirstInt(location, "type") ?? 1;
            if (type != 0)
            {
                continue;
            }

            var region = FirstString(location, "region") ?? "";
            if (string.IsNullOrWhiteSpace(region))
            {
                continue;
            }

            var countryCode = FirstString(location, "countryCode") ?? "";
            var name = FirstString(location, "name") ?? region.ToUpperInvariant();
            var country = countries.TryGetValue(countryCode, out var countryName)
                ? countryName
                : FirstString(location, "description")?.Split(',').FirstOrDefault()?.Trim() ?? name;

            result.Add(new VeePnLocation(
                Id: FirstString(location, "id") ?? $"veepn-{region}",
                Region: region,
                Name: name,
                Country: country,
                CountryCode: countryCode.ToLowerInvariant(),
                Type: type));
        }

        return result
            .GroupBy(location => $"{location.Region}:{location.Type}", StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
    }

    private static async Task<IReadOnlyList<VpnServer>> LoadVeePnRegionServersAsync(
        string token,
        VeePnLocation location,
        CancellationToken cancellationToken)
    {
        var allServers = new List<VpnServer>();

        foreach (var proxyProtocol in new[] { "http", "https" })
        {
            try
            {
                var servers = await LoadVeePnRegionServersAsync(token, location, proxyProtocol, cancellationToken);
                allServers.AddRange(servers);
            }
            catch
            {
                // Keep any other proxy protocol variants that loaded for this region.
            }
        }

        return allServers;
    }

    private static async Task<IReadOnlyList<VpnServer>> LoadVeePnRegionServersAsync(
        string token,
        VeePnLocation location,
        string proxyProtocol,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://antpeak.com/api/server/list/");
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
        request.Content = new StringContent(
            JsonSerializer.Serialize(new
            {
                protocol = proxyProtocol,
                region = location.Region,
                type = location.Type
            }),
            Encoding.UTF8,
            "application/json");

        using var response = await Client.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        using var document = JsonDocument.Parse(json);

        if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var servers = new List<VpnServer>();
        var index = 1;

        foreach (var server in data.EnumerateArray())
        {
            if (!server.TryGetProperty("addresses", out var addresses) || addresses.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var addressElement in addresses.EnumerateArray())
            {
                var address = addressElement.GetString();
                if (string.IsNullOrWhiteSpace(address))
                {
                    continue;
                }

                servers.Add(new VpnServer
                {
                    Id = $"veepn-{location.Region}-{FirstString(server, "protocol") ?? proxyProtocol}-{index}",
                    Source = "VeePN",
                    Group = "External",
                    Name = $"{location.Name} {index}",
                    Country = location.Country,
                    City = location.Name.Equals(location.Country, StringComparison.OrdinalIgnoreCase) ? "" : location.Name,
                    Code = string.IsNullOrWhiteSpace(location.CountryCode) ? "vp" : location.CountryCode,
                    Endpoint = address,
                    Port = FirstInt(server, "port"),
                    Protocol = $"{FirstString(server, "protocol") ?? proxyProtocol} proxy",
                    Payload = server.GetRawText(),
                    IsConnectableCandidate = true
                });

                index++;
            }
        }

        return servers;
    }

    private static VpnServer CreateVeePnLocationHint(VeePnLocation location)
    {
        return new VpnServer
        {
            Id = $"veepn-{location.Region}",
            Source = "VeePN",
            Group = "External",
            Name = location.Name,
            Country = location.Country,
            City = location.Name.Equals(location.Country, StringComparison.OrdinalIgnoreCase) ? "" : location.Name,
            Code = string.IsNullOrWhiteSpace(location.CountryCode) ? "vp" : location.CountryCode,
            Endpoint = "antpeak.com",
            Protocol = "Browser HTTPS proxy catalog",
            Payload = $"region={location.Region}; type={location.Type}; hydrate=apiServerList",
            IsConnectableCandidate = false
        };
    }

    private static int VeePnPriority(VeePnLocation location)
    {
        var priority = new[] { "nl", "us", "gb", "de", "fr", "ca", "sg", "jp" };
        var index = Array.FindIndex(priority, region => region.Equals(location.Region, StringComparison.OrdinalIgnoreCase));
        return index >= 0 ? index : priority.Length;
    }

    private static IReadOnlyList<VpnServer> LoadVeePnFallbackServers()
    {
        return
        [
            CreateVeePn("veepn-optimal", "Optimal location", "VeePN", "", "optimal", "optimal"),
            CreateVeePn("veepn-netherlands", "Netherlands", "Netherlands", "", "nl", "nl"),
            CreateVeePn("veepn-united-states", "United States", "United States", "", "us", "us"),
            CreateVeePn("veepn-united-kingdom", "United Kingdom", "United Kingdom", "", "gb", "gb"),
            CreateVeePn("veepn-germany", "Germany", "Germany", "", "de", "de"),
            CreateVeePn("veepn-france", "France", "France", "", "fr", "fr"),
            CreateVeePn("veepn-canada", "Canada", "Canada", "", "ca", "ca"),
            CreateVeePn("veepn-singapore", "Singapore", "Singapore", "", "sg", "sg")
        ];
    }

    private static VpnServer CreateVeePn(
        string id,
        string name,
        string country,
        string city,
        string code,
        string region)
    {
        return new VpnServer
        {
            Id = id,
            Source = "VeePN",
            Group = "External",
            Name = name,
            Country = country,
            City = city,
            Code = code,
            Endpoint = "veepn.com",
            Protocol = "Browser HTTPS proxy catalog",
            Payload = $"region={region}; endpoint=apiServerList requires free launch token",
            IsConnectableCandidate = false
        };
    }

    private static IReadOnlyList<VpnServer> ParseVivaHints(string json)
    {
        using var document = JsonDocument.Parse(json);
        var results = new List<VpnServer>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Walk(document.RootElement);
        return results;

        void Walk(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    TryAddObjectHint(element);

                    foreach (var property in element.EnumerateObject())
                    {
                        Walk(property.Value);
                    }

                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                    {
                        Walk(item);
                    }

                    break;
            }
        }

        void TryAddObjectHint(JsonElement element)
        {
            var host = FirstString(element, "host", "address", "server", "domain", "ip");
            if (string.IsNullOrWhiteSpace(host) || !seen.Add(host))
            {
                return;
            }

            results.Add(new VpnServer
            {
                Id = $"viva-{host}",
                Source = "Viva",
                Group = "External",
                Name = FirstString(element, "name", "remarks", "country") ?? host,
                Country = FirstString(element, "country", "region", "location") ?? "Viva",
                Code = "vv",
                Endpoint = host,
                Port = FirstInt(element, "port"),
                Protocol = FirstString(element, "protocol", "network", "type") ?? "V2Ray",
                Payload = element.GetRawText(),
                IsConnectableCandidate = true
            });
        }
    }

    private static string GetString(JsonElement element, string propertyName, string fallback)
    {
        return element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() ?? fallback
            : fallback;
    }

    private static string? FirstString(JsonElement element, params string[] propertyNames)
    {
        foreach (var propertyName in propertyNames)
        {
            if (element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String)
            {
                return property.GetString();
            }
        }

        return null;
    }

    private static int? FirstInt(JsonElement element, params string[] propertyNames)
    {
        foreach (var propertyName in propertyNames)
        {
            if (element.TryGetProperty(propertyName, out var property))
            {
                if (property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out var value))
                {
                    return value;
                }

                if (property.ValueKind == JsonValueKind.String && int.TryParse(property.GetString(), out value))
                {
                    return value;
                }
            }
        }

        return null;
    }

    private sealed record VeePnLaunch(string AccessToken);

    private sealed record VeePnLocation(
        string Id,
        string Region,
        string Name,
        string Country,
        string CountryCode,
        int Type);
}
