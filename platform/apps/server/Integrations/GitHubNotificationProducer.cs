using Mosaic.Server.Devices;

namespace Mosaic.Server.Integrations;

internal sealed class GitHubNotificationProducer(
    GitHubActivityStore activities, NotificationQueue queue, DeviceStore devices, TimeProvider time)
{
    private const string IntegrationId = "github";

    internal async Task DrainAsync(IntegrationCredential credential, CancellationToken cancellation,
        GitHubActivityScan? scan = null, IReadOnlyList<GitHubActivity>? fresh = null)
    {
        var checkedPulls = new Dictionary<(string Repository, int Number), bool>();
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
            var paired = devices.ListPaired();
            if (paired.Count == 0)
            {
                activities.MarkHandled(credential.Generation, activity.Id);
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

            cancellation.ThrowIfCancellationRequested();
            var targets = paired.Select(device => new NotificationTarget(device.Id, notification)).ToArray();
            var result = queue.Enqueue(IntegrationId, expiry, targets, (connection, transaction) =>
                activities.MarkHandled(connection, transaction, credential, activity, notification, targets));
            if (result == NotificationEnqueueResult.Expired)
            {
                activities.MarkHandled(credential.Generation, activity.Id);
            }
            else if (result != NotificationEnqueueResult.Accepted)
            {
                // The batch rolled back. Keep it in order and take a fresh snapshot on the next drain.
                return;
            }
        }
    }
}
