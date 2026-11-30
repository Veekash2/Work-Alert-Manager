using System.Text.RegularExpressions;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;

namespace PipelineWatch;

/// <summary>One "[Staging] URGENT …" email, parsed.</summary>
record StagingMail(string MessageId, DateTimeOffset Date, string Subject, string Summary, string Account, string AccountId, string BehindBy, string NotCompleted);

/// <summary>Reads your Gmail inbox over IMAP (Google App Password) and finds staging-sync failure emails.</summary>
static class MailWatch
{
    public const string Host = "imap.gmail.com";
    public const string SubjectFilter = "[Staging] URGENT";

    /// <param name="fromFilter">Optional: only emails whose sender contains this (e.g. a domain). Empty = any sender.</param>
    public static async Task<List<StagingMail>> Fetch(string user, string appPassword, DateTime since, string fromFilter = "", CancellationToken ct = default)
    {
        using var client = new ImapClient { Timeout = 30000 };
        await client.ConnectAsync(Host, 993, SecureSocketOptions.SslOnConnect, ct);
        try
        {
            await client.AuthenticateAsync(user.Trim(), appPassword.Replace(" ", "").Trim(), ct);
        }
        catch (Exception ex) when (ex is AuthenticationException or ImapCommandException or ImapProtocolException)
        {
            // Pass on Google's own reason — it says exactly what's wrong.
            var reason = ex.Message.Trim();
            var hint = reason.Contains("Application-specific password", StringComparison.OrdinalIgnoreCase) ? "Google wants an App Password, not your normal password."
                     : reason.Contains("IMAP", StringComparison.OrdinalIgnoreCase) && reason.Contains("disabled", StringComparison.OrdinalIgnoreCase) ? "IMAP is switched off for your account/domain — your Google Workspace admin must allow it."
                     : reason.Contains("web browser", StringComparison.OrdinalIgnoreCase) ? "Google blocked the sign-in: open https://accounts.google.com/DisplayUnlockCaptcha in your browser, then try again."
                     : reason.Contains("Invalid credentials", StringComparison.OrdinalIgnoreCase) ? "Wrong address or App Password — check the address matches the account you made the App Password in, and paste the 16 letters again."
                     : "";
            throw new Exception($"Gmail said: \"{reason}\"" + (hint != "" ? " → " + hint : ""));
        }

        var inbox = client.Inbox;
        await inbox.OpenAsync(FolderAccess.ReadOnly, ct);   // read-only: never marks anything as read
        SearchQuery query = SearchQuery.SubjectContains("URGENT")
            .And(SearchQuery.SubjectContains("Staging"))
            .And(SearchQuery.DeliveredAfter(since.Date.AddDays(-1)));
        if (!string.IsNullOrWhiteSpace(fromFilter)) query = query.And(SearchQuery.FromContains(fromFilter.Trim()));
        var uids = await inbox.SearchAsync(query, ct);

        var result = new List<StagingMail>();
        foreach (var uid in uids.Reverse().Take(50))
        {
            var msg = await inbox.GetMessageAsync(uid, ct);
            if (msg.Subject == null || !msg.Subject.Contains(SubjectFilter, StringComparison.OrdinalIgnoreCase)) continue;
            result.Add(Parse(msg.MessageId ?? $"{msg.Date:O}|{msg.Subject}", msg.Date, msg.Subject, msg.TextBody ?? StripHtml(msg.HtmlBody ?? "")));
        }
        await client.DisconnectAsync(true, ct);
        return result;
    }

    public static StagingMail Parse(string id, DateTimeOffset date, string subject, string body)
    {
        string Field(string name)
        {
            var m = Regex.Match(body, $@"{Regex.Escape(name)}\s*:\s*(.+)", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value.Trim() : "";
        }
        // "[Staging] URGENT — Payroll system pull did not complete — <account>" → "Payroll system pull did not complete"
        var summary = Regex.Replace(subject, @"^\s*\[Staging\]\s*URGENT\s*[—–-]\s*", "", RegexOptions.IgnoreCase);
        var parts = summary.Split(new[] { " — ", " – " }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 1) summary = parts[0];
        return new StagingMail(id, date, subject, summary.Trim(),
            Field("Payroll system account"), Field("Account id"), Field("Behind by"), Field("Did not complete"));
    }

    static string StripHtml(string html)
    {
        var text = Regex.Replace(html, @"<(br|/p|/div|/tr)[^>]*>", "\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, "<[^>]+>", "");
        return System.Net.WebUtility.HtmlDecode(text);
    }
}
