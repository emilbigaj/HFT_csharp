using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;

namespace Tools;

/// One Telegram destination: a bot and the chat it writes to. Read from a .telegramconfig file (whole-file JSON) in a
/// server's or a strategy's Telegram folder, so the secrets stay OUT of source control.
[RegisterJson]
public struct TelegramConfig
{
    public string ApiToken;
    public string ChatId;
}

/// Sends text to one Telegram chat from its own background thread, at most one message every 3 seconds.
/// Cold path: it allocates and makes HTTP calls, so it lives in a process with no hot path (Logging); a trading
/// process hands its text to Logging. https://core.telegram.org/bots/api#available-methods
public sealed class Telegram : IDisposable
{
    private const string ApiBase = "https://api.telegram.org/";
    private const int MaxMessageLength = 4000;
    private static readonly TimeSpan SendInterval = TimeSpan.FromSeconds(3);
    private static readonly string Separator = Environment.NewLine + Environment.NewLine;

    public Logger? Logger { get; set; }   // where delivery failures go; none (or a failing one) means the console

    private readonly string _chatId;
    private readonly HttpClient _http;
    private readonly BlockingCollection<string> _queue = new BlockingCollection<string>();
    private readonly Thread _thread;
    private volatile bool _disposed;

    /// Reads the bot and the chat from configFilePath and starts the sending thread.
    /// Throws if the file is missing, is not JSON, or names no bot or no chat.
    public Telegram(FileSystemPath configFilePath)
    {
        TelegramConfig telegramConfig = Json.Deserialize<TelegramConfig>(System.IO.File.ReadAllText(configFilePath));
        if (string.IsNullOrEmpty(telegramConfig.ApiToken) || string.IsNullOrEmpty(telegramConfig.ChatId))
            throw new InvalidOperationException($"Telegram.Telegram({configFilePath}): ApiToken or ChatId is empty, both must be set; fill them in and restart Logging");

        _chatId = telegramConfig.ChatId;
        _http = new HttpClient { BaseAddress = new Uri($"{ApiBase}bot{telegramConfig.ApiToken}/") };
        _thread = LowLatency.StartBackgroundThread("Telegram", ConsumeLoop);
    }

    public void Send(params object[] objects)
    {
        if (_disposed) return;
        try
        {
            _queue.Add(string.Join(Environment.NewLine, objects));
        }
        catch
        {
        }
    }

    private void ConsumeLoop()
    {
        StringBuilder buffer = new(MaxMessageLength);
        try
        {
            foreach (string first in _queue.GetConsumingEnumerable())
            {
                AppendOrChunk(buffer, first);
                while (_queue.TryTake(out string? next))
                {
                    AppendOrChunk(buffer, next);
                }
                Flush(buffer);
            }
        }
        catch (Exception exception)
        {
            try { if (Logger is null) Console.WriteLine(exception); else Logger.Log("Telegram", exception); } catch { Console.WriteLine(exception); }
        }
    }

    private void AppendOrChunk(StringBuilder builder, string item)
    {
        // Fits in one message: flush pending if it won't co-pack, then append whole — never split an item that didn't need it.
        if (item.Length <= MaxMessageLength)
        {
            int sepLen = builder.Length == 0 ? 0 : Separator.Length;
            if (builder.Length + sepLen + item.Length > MaxMessageLength)
            {
                Flush(builder);
            }
            if (builder.Length > 0) builder.Append(Separator);
            builder.Append(item);
            return;
        }

        // Item exceeds a single Telegram message: flush pending, then split across N full-sized messages.
        Flush(builder);
        int idx = 0;
        while (idx < item.Length)
        {
            int take = Math.Min(item.Length - idx, MaxMessageLength);
            builder.Append(item, idx, take);
            idx += take;
            if (idx < item.Length)
            {
                Flush(builder);
            }
        }
    }

    private void Flush(StringBuilder builder)
    {
        if (builder.Length == 0) return;

        string text = builder.ToString();
        builder.Clear();

        try
        {
            string endpoint = $"sendMessage?chat_id={_chatId}&text={WebUtility.UrlEncode(text)}";
            using HttpResponseMessage response = _http.Send(new HttpRequestMessage(HttpMethod.Get, endpoint));
            response.EnsureSuccessStatusCode();
        }
        catch (Exception exception)
        {
            try { if (Logger is null) Console.WriteLine(exception); else Logger.Log("Telegram", text, exception); } catch { Console.WriteLine(exception); }
        }

        Thread.Sleep(SendInterval);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _queue.CompleteAdding();
        try { _thread.Join(TimeSpan.FromSeconds(10)); } catch { }

        _http.Dispose();
        _queue.Dispose();
        // The owner's Logger may be gone once this returns; a thread still running reports to the console instead
        Logger = null;
    }
}
