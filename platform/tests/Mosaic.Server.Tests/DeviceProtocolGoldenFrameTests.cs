using System.Text;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using Mosaic.Device.V1;
using Mosaic.Server.Devices;

namespace Mosaic.Server.Tests;

// Checks the C# bindings against platform/packages/protocols/testdata/frames.txt.
// The firmware host test checks the same file with nanopb, so both sides agree on
// every byte. See the wiki's Device Connection Protocol and Notification Delivery Protocol.
public sealed class DeviceProtocolGoldenFrameTests
{
    private static readonly ByteString AuthSecret = ByteString.CopyFrom([.. Enumerable.Range(0, 32).Select(value => (byte)value)]);
    private const string RequestId = "0123456789abcdef0123456789abcdef";

    private static readonly IReadOnlyDictionary<string, IMessage> ValidDeviceFrames = new Dictionary<string, IMessage>
    {
        ["connect"] = new DeviceToBackendEnvelope
        {
            Connect = new DeviceConnect { ProtocolVersion = 1, AuthSecret = AuthSecret },
        },
        ["receipt_stored"] = Receipt(NotificationReceiptStatus.Stored),
        ["receipt_duplicate"] = Receipt(NotificationReceiptStatus.Duplicate),
        ["receipt_invalid"] = Receipt(NotificationReceiptStatus.Invalid),
        // A status this build doesn't know is kept, so it re-encodes unchanged.
        ["receipt_unknown_status"] = Receipt((NotificationReceiptStatus)7),
        ["action_request"] = ActionRequest("n-0001", "approve"),
        ["action_request_full"] = ActionRequest(new string('N', 63), new string('A', 31)),
    };

    private static readonly IReadOnlyDictionary<string, IMessage> ValidServerFrames = new Dictionary<string, IMessage>
    {
        ["paired"] = new BackendToDeviceEnvelope { Paired = new DevicePaired() },
        ["pairing_pending"] = new BackendToDeviceEnvelope { PairingPending = Pending() },
        ["rejected_malformed_request"] = Rejected(ConnectionRejectReason.MalformedRequest),
        ["rejected_unsupported_version"] = Rejected(ConnectionRejectReason.UnsupportedVersion),
        ["rejected_credential_revoked"] = Rejected(ConnectionRejectReason.CredentialRevoked),
        ["rejected_server_busy"] = Rejected(ConnectionRejectReason.ServerBusy),
        ["notification"] = new BackendToDeviceEnvelope { Notification = TestNotification() },
        ["notification_full"] = new BackendToDeviceEnvelope { Notification = FullNotification() },
        ["notification_no_priority"] = new BackendToDeviceEnvelope
        {
            Notification = TestNotification(NotificationPriority.Unspecified),
        },
        ["notification_approve"] = ApproveNotification(),
        ["notification_full_actions"] = FullActionNotification(),
        ["action_succeeded"] = ActionResult(NotificationActionOutcome.Succeeded),
        ["action_failed_retryable"] = ActionResult(NotificationActionOutcome.FailedRetryable, "Couldn't reach GitHub"),
        ["action_failed_final"] = ActionResult(NotificationActionOutcome.FailedFinal, "PR closed"),
        ["action_outcome_unspecified"] = ActionResult(NotificationActionOutcome.Unspecified),
        ["action_outcome_unknown"] = ActionResult((NotificationActionOutcome)7),
    };

    private static readonly string[] IgnoredFrames = ["d2s unknown_payload", "b2d unknown_payload"];

    // Each frame decodes in C#, but the field's length breaks its nanopb limit.
    private static readonly IReadOnlyDictionary<string, Func<IMessage, bool>> BadLengthFrames =
        new Dictionary<string, Func<IMessage, bool>>
        {
            ["d2s connect_secret_long"] = message => SecretLength(message) > AuthSecretLength,
            ["d2s connect_secret_short"] = message => SecretLength(message) < AuthSecretLength,
            ["b2d pairing_pending_code_long"] = message =>
                ((BackendToDeviceEnvelope)message).PairingPending.Code.Length
                    > UsableStringLength(PairingPending.Descriptor.FindFieldByName("code")),
            ["b2d notification_title_long"] = message =>
                Encoding.UTF8.GetByteCount(((BackendToDeviceEnvelope)message).Notification.Title)
                    > UsableStringLength(Notification.Descriptor.FindFieldByName("title")),
            ["b2d notification_actions_too_many"] = message =>
                ((BackendToDeviceEnvelope)message).Notification.Actions.Count
                    > Notification.Descriptor.FindFieldByName("actions").GetOptions().GetExtension(NanopbExtensions.Nanopb).MaxCount,
            ["b2d notification_action_label_long"] = message =>
                Encoding.UTF8.GetByteCount(((BackendToDeviceEnvelope)message).Notification.Actions[0].Label)
                    > UsableStringLength(NotificationAction.Descriptor.FindFieldByName("label")),
            ["d2s action_request_id_long"] = message =>
                ((DeviceToBackendEnvelope)message).NotificationActionRequest.RequestId.Length
                    > UsableStringLength(NotificationActionRequest.Descriptor.FindFieldByName("request_id")),
            ["b2d action_reason_long"] = message =>
                Encoding.UTF8.GetByteCount(((BackendToDeviceEnvelope)message).NotificationActionResult.Reason)
                    > UsableStringLength(NotificationActionResult.Descriptor.FindFieldByName("reason")),
        };

    private static int AuthSecretLength => MaxSize(DeviceConnect.Descriptor.FindFieldByName("auth_secret"));

    private static readonly string[] TruncatedFrames =
        ["d2s connect_truncated", "b2d pairing_pending_truncated", "b2d notification_truncated", "b2d action_result_truncated"];

    // 2026-11-05 18:30 UTC.
    private const long TestOccurredAt = 1793903400;

    public static TheoryData<string> FrameKeys => [.. Frames.Value.Keys];

    private static readonly Lazy<IReadOnlyDictionary<string, Frame>> Frames = new(LoadFrames);

    [Fact]
    public void FixtureAndExpectationsCoverTheSameFrames()
    {
        var expected = ValidDeviceFrames.Keys.Select(name => $"d2s {name}")
            .Concat(ValidServerFrames.Keys.Select(name => $"b2d {name}"))
            .Concat(IgnoredFrames)
            .Concat(BadLengthFrames.Keys)
            .Concat(TruncatedFrames)
            .Order(StringComparer.Ordinal);

        Assert.Equal(expected, Frames.Value.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void FixtureCoversEveryRejectReasonAndHandshakeReply()
    {
        var reasons = ValidServerFrames.Values.Cast<BackendToDeviceEnvelope>()
            .Where(frame => frame.PayloadCase == BackendToDeviceEnvelope.PayloadOneofCase.Rejected)
            .Select(frame => frame.Rejected.Reason);
        var expectedReasons = Enum.GetValues<ConnectionRejectReason>().Where(reason => reason != ConnectionRejectReason.Unspecified);
        Assert.Equal(expectedReasons.Order(), reasons.Order());

        var cases = ValidServerFrames.Values.Cast<BackendToDeviceEnvelope>().Select(frame => frame.PayloadCase).ToHashSet();
        Assert.Contains(BackendToDeviceEnvelope.PayloadOneofCase.Paired, cases);
        Assert.Contains(BackendToDeviceEnvelope.PayloadOneofCase.PairingPending, cases);
        Assert.Contains(BackendToDeviceEnvelope.PayloadOneofCase.Notification, cases);
    }

    [Fact]
    public void FixtureCoversEveryReceiptStatus()
    {
        var statuses = ValidDeviceFrames.Values.Cast<DeviceToBackendEnvelope>()
            .Where(frame => frame.PayloadCase == DeviceToBackendEnvelope.PayloadOneofCase.NotificationReceipt)
            .Select(frame => frame.NotificationReceipt.Status)
            .Where(Enum.IsDefined);
        var expected = Enum.GetValues<NotificationReceiptStatus>().Where(status => status != NotificationReceiptStatus.Unspecified);
        Assert.Equal(expected.Order(), statuses.Order());
    }

    [Fact]
    public void TheFullNotificationFillsEveryFieldToItsLimit()
    {
        var notification = ((BackendToDeviceEnvelope)ValidServerFrames["notification_full"]).Notification;
        foreach (var field in Notification.Descriptor.Fields.InFieldNumberOrder()
            .Where(field => field.FieldType == Google.Protobuf.Reflection.FieldType.String))
        {
            var value = (string)field.Accessor.GetValue(notification);
            Assert.Equal(UsableStringLength(field), Encoding.UTF8.GetByteCount(value));
        }
    }

    [Fact]
    public void TheFullActionNotificationFillsTheNanopbActionArraysAndPassesServerValidation()
    {
        var notification = ((BackendToDeviceEnvelope)Parse(Frames.Value["b2d notification_full_actions"])).Notification;
        var actions = Notification.Descriptor.FindFieldByName("actions");
        Assert.Equal(actions.GetOptions().GetExtension(NanopbExtensions.Nanopb).MaxCount, notification.Actions.Count);
        foreach (var action in notification.Actions)
        {
            foreach (var field in NotificationAction.Descriptor.Fields.InFieldNumberOrder()
                .Where(field => field.FieldType == Google.Protobuf.Reflection.FieldType.String))
            {
                Assert.Equal(UsableStringLength(field), Encoding.UTF8.GetByteCount((string)field.Accessor.GetValue(action)));
            }
        }
        Assert.Null(NotificationRules.Check(notification));
    }

    [Theory]
    [InlineData("action_succeeded", true)]
    [InlineData("action_failed_retryable", true)]
    [InlineData("action_failed_final", true)]
    [InlineData("action_outcome_unspecified", false)]
    [InlineData("action_outcome_unknown", false)]
    [InlineData("action_reason_long", false)]
    public void OnlyContractCompliantActionResultsMayBeSent(string name, bool valid)
    {
        var result = ((BackendToDeviceEnvelope)Parse(Frames.Value[$"b2d {name}"])).NotificationActionResult;
        Assert.Equal(valid, NotificationRules.Check(result) is null);
    }

    [Theory]
    [MemberData(nameof(FrameKeys))]
    public void FrameDecodesAsItsKindRequires(string key)
    {
        var frame = Frames.Value[key];

        switch (frame.Kind)
        {
            case "valid":
                var expected = (frame.FromDevice ? ValidDeviceFrames : ValidServerFrames)[frame.Name];
                var decoded = Parse(frame);
                Assert.Equal(expected, decoded);
                Assert.Equal(frame.Bytes, decoded.ToByteArray());
                Assert.Equal(frame.Bytes, expected.ToByteArray());
                Assert.True(frame.Bytes.Length <= MaxFrameBytes(frame.FromDevice));
                break;

            case "ignored":
                Assert.Contains(key, IgnoredFrames);
                Assert.Equal(0, PayloadCase(Parse(frame)));
                break;

            case "bad_length":
                // The C# bindings enforce no nanopb limits, so this decodes. The server
                // must reject it by comparing the field with its declared limit.
                Assert.True(BadLengthFrames[key](Parse(frame)));
                break;

            case "truncated":
                Assert.Throws<InvalidProtocolBufferException>(() => Parse(frame));
                break;

            default:
                Assert.Fail($"Unknown frame kind '{frame.Kind}' for {key}.");
                break;
        }
    }

    [Fact]
    public void NanopbLimitsAreReadableFromTheBindings()
    {
        // The server's field checks (#103) can read limits from the descriptors
        // instead of copying them.
        var secret = DeviceConnect.Descriptor.FindFieldByName("auth_secret");
        Assert.Equal(32, MaxSize(secret));
        Assert.True(secret.GetOptions().GetExtension(NanopbExtensions.Nanopb).FixedLength);
        Assert.Equal(8, UsableStringLength(PairingPending.Descriptor.FindFieldByName("code")));

        // Notification limits (#102), in UTF-8 bytes. The server truncates to these before sending.
        Assert.Equal(63, UsableStringLength(Notification.Descriptor.FindFieldByName("id")));
        Assert.Equal(31, UsableStringLength(Notification.Descriptor.FindFieldByName("source")));
        Assert.Equal(127, UsableStringLength(Notification.Descriptor.FindFieldByName("title")));
        Assert.Equal(1023, UsableStringLength(Notification.Descriptor.FindFieldByName("text")));
        Assert.Equal(63, UsableStringLength(NotificationReceipt.Descriptor.FindFieldByName("notification_id")));
    }

    private static PairingPending Pending() => new() { Code = "K7QF2M9X", ExpiresInSeconds = 600 };

    private static Notification TestNotification(NotificationPriority priority = NotificationPriority.Normal) => new()
    {
        Id = "n-0001",
        Priority = priority,
        Source = "Mosaic",
        Title = "Test notification",
        OccurredAt = TestOccurredAt,
    };

    private static Notification FullNotification() => new()
    {
        Id = new string('I', 63),
        Priority = NotificationPriority.High,
        Source = new string('S', 31),
        Title = string.Concat(Enumerable.Repeat("é", 63)) + "!",
        Text = new string('T', 1023),
        OccurredAt = TestOccurredAt,
    };

    private static BackendToDeviceEnvelope ApproveNotification() => new()
    {
        Notification = new Notification
        {
            Id = "n-0001",
            Priority = NotificationPriority.Normal,
            Source = "GitHub",
            Title = "Review requested: Sample",
            OccurredAt = TestOccurredAt,
            Actions = { new NotificationAction
            {
                ActionId = "approve",
                Label = "Approve",
                RequiresConfirmation = true,
                RunningText = "Approving…",
                SuccessText = "Approved ✓",
            } },
        },
    };

    private static BackendToDeviceEnvelope FullActionNotification()
    {
        var notification = FullNotification();
        foreach (var id in new[] { 'A', 'B' })
        {
            notification.Actions.Add(new NotificationAction
            {
                ActionId = new string(id, 31),
                Label = new string('L', 47),
                RequiresConfirmation = true,
                RunningText = string.Concat(Enumerable.Repeat("é", 23)) + "!",
                SuccessText = new string('S', 47),
            });
        }
        return new BackendToDeviceEnvelope { Notification = notification };
    }

    private static DeviceToBackendEnvelope ActionRequest(string notificationId, string actionId) => new()
    {
        NotificationActionRequest = new NotificationActionRequest
        {
            NotificationId = notificationId,
            ActionId = actionId,
            RequestId = RequestId,
        },
    };

    private static BackendToDeviceEnvelope ActionResult(NotificationActionOutcome outcome, string reason = "") => new()
    {
        NotificationActionResult = new NotificationActionResult
        {
            NotificationId = "n-0001",
            ActionId = "approve",
            RequestId = RequestId,
            Outcome = outcome,
            Reason = reason,
        },
    };

    private static DeviceToBackendEnvelope Receipt(NotificationReceiptStatus status) =>
        new() { NotificationReceipt = new NotificationReceipt { NotificationId = "n-0001", Status = status } };

    private static BackendToDeviceEnvelope Rejected(ConnectionRejectReason reason) =>
        new() { Rejected = new ConnectionRejected { Reason = reason } };

    private static IMessage Parse(Frame frame) => frame.FromDevice
        ? DeviceToBackendEnvelope.Parser.ParseFrom(frame.Bytes)
        : BackendToDeviceEnvelope.Parser.ParseFrom(frame.Bytes);

    private static int PayloadCase(IMessage message) => message switch
    {
        DeviceToBackendEnvelope device => (int)device.PayloadCase,
        BackendToDeviceEnvelope server => (int)server.PayloadCase,
        _ => throw new ArgumentOutOfRangeException(nameof(message)),
    };

    private static int SecretLength(IMessage message) => ((DeviceToBackendEnvelope)message).Connect.AuthSecret.Length;

    private static int MaxSize(FieldDescriptor field) => field.GetOptions().GetExtension(NanopbExtensions.Nanopb).MaxSize;

    // A nanopb string max_size includes the terminating NUL.
    private static int UsableStringLength(FieldDescriptor field) => MaxSize(field) - 1;

    // Mirrors the generated nanopb _size constants (events.pb.h): the largest message
    // in each direction. The fixed WebSocket frame limits sit above these (Device
    // Connection Protocol, section 1); changing a size means regenerating.
    private static int MaxFrameBytes(bool fromDevice) => fromDevice ? 135 : 1640;

    private static IReadOnlyDictionary<string, Frame> LoadFrames()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "testdata", "frames.txt");
        var frames = new Dictionary<string, Frame>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(path))
        {
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var parts = line.Split(' ');
            Assert.True(parts.Length == 4, $"Malformed frame line: {line}");
            Assert.True(parts[0] is "d2s" or "b2d", $"Unknown direction in: {line}");
            var frame = new Frame(parts[0] == "d2s", parts[1], parts[2], Convert.FromHexString(parts[3]));
            Assert.True(frames.TryAdd($"{parts[0]} {parts[1]}", frame), $"Duplicate frame: {line}");
        }

        return frames;
    }

    private sealed record Frame(bool FromDevice, string Name, string Kind, byte[] Bytes);
}
