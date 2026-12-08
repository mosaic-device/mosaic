using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Mosaic.Device.V1;
using Mosaic.Server.Devices;

namespace Mosaic.Server.Integrations;

internal static partial class GitHubNotificationContent
{
    private const int BodyCharacters = 280;
    private const string Ellipsis = "…";

    internal static Notification? Build(GitHubActivity activity, string accountId)
    {
        var title = activity.Kind == "ci_failure" ? Normalize(activity.Title) : Plain(activity.Title);
        var repository = Normalize(activity.Repository);
        if (activity.OccurredAt <= 0 || repository.Length == 0)
        {
            return null;
        }

        var id = SHA256.HashData(Encoding.UTF8.GetBytes($"{accountId}:{activity.Id}"));
        var notification = new Notification
        {
            Id = "github-" + Convert.ToHexStringLower(id.AsSpan(0, 20)),
            Source = "GitHub",
            OccurredAt = activity.OccurredAt,
        };

        if (activity is { Kind: "review_requested", PullNumber: > 0 and var number, Author: { } author }
            && Normalize(author) is { Length: > 0 } name)
        {
            notification.Priority = NotificationPriority.Normal;
            var pullNumber = number.ToString(CultureInfo.InvariantCulture);
            notification.Title = "Review requested: " + (title.Length > 0 ? title : $"PR #{pullNumber}");
            notification.Text = $"{name} · {repository}#{pullNumber}";
            notification.Actions.Add(new NotificationAction
            {
                ActionId = "approve",
                Label = "Approve",
                RunningText = "Approving…",
                SuccessText = "Approved ✓",
                RequiresConfirmation = true,
            });
        }
        else if (activity is { Kind: "ci_failure", Branch: { } branch } && Normalize(branch) is { Length: > 0 } branchName)
        {
            notification.Priority = NotificationPriority.High;
            notification.Title = "Build failed: " + (title.Length > 0 ? title : "Workflow");
            notification.Text = $"{repository} · {branchName}";
        }
        else
        {
            return null;
        }

        notification.Title = Limit(notification.Title, NotificationRules.MaxTitleBytes, int.MaxValue, atWord: false);
        notification.Text = Limit(notification.Text, NotificationRules.MaxTextBytes, BodyCharacters, atWord: true);
        return notification;
    }

    private static string Plain(string value)
    {
        var text = CodeBlocks().Replace(value, " ");
        text = Images().Replace(text, " ");
        text = Links().Replace(text, "$1");
        text = HtmlTags().Replace(text, "");
        text = WebAddresses().Replace(text, " ");
        if (text.Contains('\n', StringComparison.Ordinal))
        {
            text = BlockMarkers().Replace(text, "");
        }
        text = InlineMarkers().Replace(text, "$1$2$3$4");
        return Normalize(text);
    }

    private static string Normalize(string value) => Whitespace().Replace(value, " ").Trim();

    private static string Limit(string value, int maxBytes, int maxCharacters, bool atWord)
    {
        if (Encoding.UTF8.GetByteCount(value) <= maxBytes && new StringInfo(value).LengthInTextElements <= maxCharacters)
        {
            return value;
        }

        var room = maxBytes - Encoding.UTF8.GetByteCount(Ellipsis);
        var position = 0;
        var word = 0;
        for (var count = 0; position < value.Length && count < maxCharacters - 1; count++)
        {
            if (value[position] == ' ')
            {
                word = position;
            }
            var length = StringInfo.GetNextTextElementLength(value.AsSpan(position));
            room -= Encoding.UTF8.GetByteCount(value.AsSpan(position, length));
            if (room < 0)
            {
                break;
            }
            position += length;
        }

        // Preserve the first token even when it is longer than the whole field.
        return value[..(atWord && word > 0 ? word : position)].TrimEnd() + Ellipsis;
    }

    [GeneratedRegex("(?ms)^[ \\t]*(?:\x60{3,}|~{3,})[^\\r\\n]*(?:\\r?\\n|$).*?(?:^[ \\t]*(?:\x60{3,}|~{3,})[^\\r\\n]*|\\z)|(?m:^[ \\t]{4,}\\S[^\\r\\n]*)")]
    private static partial Regex CodeBlocks();

    [GeneratedRegex(@"!\[[^\]\r\n]*\](?:\((?:[^()\r\n]|\([^()\r\n]*\))*\)|\[[^\]\r\n]*\])")]
    private static partial Regex Images();

    [GeneratedRegex(@"\[([^\]\r\n]*)\](?:\((?:[^()\r\n]|\([^()\r\n]*\))*\)|\[[^\]\r\n]*\])")]
    private static partial Regex Links();

    [GeneratedRegex(@"(?i)<?(?:https?://|www\.)[^\s<>]+>?")]
    private static partial Regex WebAddresses();

    [GeneratedRegex(@"</?[A-Za-z][^<>\r\n]*>")]
    private static partial Regex HtmlTags();

    [GeneratedRegex(@"(?m)^[ \t]*(?:#{1,6}|>|[-*+]|\d+[.)])[ \t]+")]
    private static partial Regex BlockMarkers();

    [GeneratedRegex("\x60+([^\x60\\r\\n]+)\x60+|(?<![\\w*])\\*{1,3}([^*\\r\\n]+)\\*{1,3}(?![\\w*])|(?<!\\w)_{1,3}([^_\\r\\n]+)_{1,3}(?!\\w)|~~([^~\\r\\n]+)~~")]
    private static partial Regex InlineMarkers();

    [GeneratedRegex(@"[\s\p{Cc}]+")]
    private static partial Regex Whitespace();
}
