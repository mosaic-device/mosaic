using Mosaic.Device.V1;
using Mosaic.Server.Devices;

namespace Mosaic.Server.Tests.Devices;

/// <summary>The field rules a notification must meet before it is sent (Notification Delivery Protocol, section 3).</summary>
public sealed class NotificationRulesTests
{
    [Fact]
    public void TheTestNotificationMeetsEveryRule() =>
        Assert.Null(NotificationRules.Check(DeviceApi.TestNotification(DateTimeOffset.FromUnixTimeSeconds(1793903400))));

    [Fact]
    public void EveryFieldAtItsLimitIsAllowed()
    {
        var notification = Valid();
        notification.Id = new string('~', NotificationRules.MaxIdLength);
        notification.Priority = NotificationPriority.High;
        notification.Source = new string('s', NotificationRules.MaxSourceBytes);
        // 42 three-byte characters and one byte: exactly 127 bytes.
        notification.Title = new string('€', 42) + "t";
        notification.Text = new string('x', NotificationRules.MaxTextBytes);

        Assert.Null(NotificationRules.Check(notification));
        Assert.Null(NotificationRules.Check(new Notification(notification) { Text = "" }));
    }

    public static TheoryData<string, Action<Notification>> Broken() => new()
    {
        { "empty ID", notification => notification.Id = "" },
        { "ID too long", notification => notification.Id = new string('a', NotificationRules.MaxIdLength + 1) },
        { "ID with a control character", notification => notification.Id = "test\n1" },
        { "ID beyond ASCII", notification => notification.Id = "tést" },
        { "no priority", notification => notification.Priority = NotificationPriority.Unspecified },
        { "unknown priority", notification => notification.Priority = (NotificationPriority)7 },
        { "empty source", notification => notification.Source = "" },
        { "source too long", notification => notification.Source = new string('s', NotificationRules.MaxSourceBytes + 1) },
        { "empty title", notification => notification.Title = "" },
        // 128 bytes in 43 characters: under the limit counted in characters, over it in bytes.
        { "title too long in bytes", notification => notification.Title = new string('€', 42) + "tt" },
        { "text too long", notification => notification.Text = new string('x', NotificationRules.MaxTextBytes + 1) },
        // The device's strings end at the first NUL: these would show as empty or cut short.
        { "source starting with NUL", notification => notification.Source = "\0Mosaic" },
        { "title that is only NUL", notification => notification.Title = "\0" },
        { "text with a NUL inside", notification => notification.Text = "Sent from\0 the admin app." },
        { "no time", notification => notification.OccurredAt = 0 },
        { "time before 1970", notification => notification.OccurredAt = -1 },
    };

    [Theory]
    [MemberData(nameof(Broken))]
    public void ABrokenFieldIsRefused(string reason, Action<Notification> breakIt)
    {
        var notification = Valid();
        breakIt(notification);

        Assert.True(NotificationRules.Check(notification) is not null, reason);
    }

    [Fact]
    public void ActionIdsAreUniqueAndDisplayTextFitsInUtf8()
    {
        var notification = Valid();
        var action = new NotificationAction
        {
            ActionId = "approve",
            Label = "Approve",
            RunningText = "Approving…",
            SuccessText = new string('é', 23) + "!",
            RequiresConfirmation = true,
        };
        notification.Actions.Add(action);
        Assert.Null(NotificationRules.Check(notification));

        notification.Actions.Add(action.Clone());
        Assert.NotNull(NotificationRules.Check(notification));
        notification.Actions.RemoveAt(1);
        action.SuccessText += "!";
        Assert.NotNull(NotificationRules.Check(notification));
        action.SuccessText = "Approved ✓";
        action.RunningText = "";
        Assert.NotNull(NotificationRules.Check(notification));
        action.RunningText = "Approving\0";
        Assert.NotNull(NotificationRules.Check(notification));
    }

    [Fact]
    public void ActionResultChecksCorrelationAndFailureText()
    {
        var result = new NotificationActionResult
        {
            NotificationId = "n-0001",
            ActionId = "approve",
            RequestId = "0123456789abcdef0123456789abcdef",
            Outcome = NotificationActionOutcome.FailedRetryable,
            Reason = new string('é', 47) + "!",
        };
        Assert.Null(NotificationRules.Check(result));
        Assert.NotNull(NotificationRules.Check(new NotificationActionResult(result) { NotificationId = "" }));
        Assert.NotNull(NotificationRules.Check(new NotificationActionResult(result) { ActionId = "bad id" }));
        Assert.NotNull(NotificationRules.Check(new NotificationActionResult(result) { RequestId = result.RequestId.ToUpperInvariant() }));
        Assert.NotNull(NotificationRules.Check(new NotificationActionResult(result) { Reason = "" }));
        Assert.NotNull(NotificationRules.Check(new NotificationActionResult(result) { Reason = "Bad\0reason" }));
        Assert.NotNull(NotificationRules.Check(new NotificationActionResult(result) { Outcome = NotificationActionOutcome.Succeeded }));
    }

    private static Notification Valid() => new()
    {
        Id = "n-0001",
        Priority = NotificationPriority.Normal,
        Source = "Mosaic",
        Title = "Test notification",
        Text = "",
        OccurredAt = 1793903400,
    };
}
