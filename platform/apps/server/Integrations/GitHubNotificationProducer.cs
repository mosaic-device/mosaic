using Mosaic.Server.Devices;

namespace Mosaic.Server.Integrations;

internal sealed class GitHubNotificationProducer(
    GitHubActivityStore activities, NotificationQueue queue, TimeProvider time)
{
    private const string IntegrationId = "github";

    internal async Task DrainAsync(IntegrationCredential credential, CancellationToken cancellation,
        GitHubActivityScan? scan = null, IReadOnlyList<GitHubActivity>? fresh = null)
    {
        var checkedPulls = new Dictionary<(string Repository, int Number), bool>();
        var blockedDevices = new HashSet<long>();
        var confirmed = fresh?.Select(activity => activity.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var activity in activities.ReadUnhandled())
        {
            cancellation.ThrowIfCancellationRequested();
            var notification = GitHubNotificationContent.Build(activity, credential.AccountId);
            var now = time.GetUtcNow();
            if (notification is null || activity.OccurredAt <= now.AddHours(-3).ToUnixTimeSeconds())
            {
                activities.MarkHandled(credential.Generation, activity.Id);
                continue;
            }
            var expiry = DateTimeOffset.FromUnixTimeSeconds(activity.OccurredAt).AddHours(3);
            var recipients = activities.PendingRecipients(credential.Generation, activity.Id);
            if (recipients.All(blockedDevices.Contains))
            {
                continue;
            }

            if (activity.PullNumber is { } number && activity.Kind == "review_requested"
                && confirmed?.Contains(activity.Id) != true)
            {
                if (scan is null || scan.RateLimitedUntil > 0)
                {
                    // Previously discovered CI can still be delivered while GitHub reads are backed off.
                    continue;
                }
                var key = (activity.Repository, number);
                if (!checkedPulls.TryGetValue(key, out var requested))
                {
                    requested = await scan.ReviewStillRequestedAsync(activity.Repository, number, cancellation);
                    checkedPulls.Add(key, requested);
                }
                if (!requested)
                {
                    activities.MarkHandled(credential.Generation, activity.Id);
                    continue;
                }
            }

            foreach (var device in recipients)
            {
                cancellation.ThrowIfCancellationRequested();
                if (blockedDevices.Contains(device))
                {
                    continue;
                }

                var target = new NotificationTarget(device, notification);
                var result = queue.Enqueue(IntegrationId, expiry, [target], (connection, transaction) =>
                    activities.CompleteRecipient(connection, transaction, credential, activity, target));
                if (result == NotificationEnqueueResult.Expired)
                {
                    activities.MarkHandled(credential.Generation, activity.Id);
                    break;
                }
                if (result == NotificationEnqueueResult.ProducerUnavailable)
                {
                    return;
                }
                if (result is NotificationEnqueueResult.QueueFull or NotificationEnqueueResult.DeviceUnavailable)
                {
                    // Preserve order on this device while continuing to admit work for the others.
                    blockedDevices.Add(device);
                }
            }
        }
    }
}
