// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using FluentFlyout.Classes.Settings;
using System.Net.Http;
using System.Net.Http.Json;

namespace FluentFlyoutWPF.Classes.Clients;

public sealed class FluentFlyoutApiClient
{
    private static readonly object _lock = new();
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(2);
    private static readonly Uri _uri = new("https://fluentflyout.com/api/");
    private const int MaxConsecutiveTimeouts = 1;

    private static int _consecutiveTimeouts;
    private static HttpClient _client;

    static FluentFlyoutApiClient()
    {
        _client = CreateClient();
    }

    /// <summary>Puru never talks to fluentflyout.com (telemetry, experiments, update checks).</summary>
    public static readonly bool Enabled = false;

    public static async Task<string> GetStringAsync(string endpoint)
    {
        if (!Enabled)
            throw new HttpRequestException("Network calls to fluentflyout.com are turned off in Puru");

        UpdateUserAgent();
        try
        {
            var result = await _client.GetStringAsync(endpoint);
            OnRequestSucceeded();
            return result;
        }
        catch (Exception ex) when (IsTimeout(ex))
        {
            OnRequestTimedOut();
            throw;
        }
    }

    public static async Task PostAsJsonAsync<T>(string endpoint, T content)
    {
        if (!Enabled)
            return;

        UpdateUserAgent();
        try
        {
            await _client.PostAsJsonAsync(endpoint, content);
            OnRequestSucceeded();

        }
        catch (Exception ex) when (IsTimeout(ex))
        {
            OnRequestTimedOut();
            throw;
        }
    }

    private static bool IsTimeout(Exception ex)
    {
        return ex is TaskCanceledException { InnerException: TimeoutException }
            || ex is TimeoutException;
    }

    private static void OnRequestSucceeded()
    {
        Interlocked.Exchange(ref _consecutiveTimeouts, 0);
    }

    private static void OnRequestTimedOut()
    {
        int count = Interlocked.Increment(ref _consecutiveTimeouts);
        if (count >= MaxConsecutiveTimeouts)
        {
            RenewClient();
        }
    }


    private static HttpClient CreateClient()
    {
        return new HttpClient
        {
            Timeout = _timeout,
            BaseAddress = _uri
        };
    }

    private static void UpdateUserAgent()
    {
        string appVersion = SettingsManager.Current.LastKnownVersion;
        string normalizedVersion = string.IsNullOrWhiteSpace(appVersion) ? "unknown" : appVersion;

        _client.DefaultRequestHeaders.UserAgent.Clear();
        _client.DefaultRequestHeaders.UserAgent.ParseAdd($"FluentFlyout/{normalizedVersion}");
    }

    private static void RenewClient()
    {
        lock (_lock)
        {
            if (Interlocked.CompareExchange(ref _consecutiveTimeouts, 0, MaxConsecutiveTimeouts) < MaxConsecutiveTimeouts)
                return;

            _client.Dispose();
            _client = CreateClient();
            Interlocked.Exchange(ref _consecutiveTimeouts, 0);
        }
    }
}