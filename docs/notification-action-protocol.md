# Notification actions

Proposed addition to the [Notification Delivery Protocol](https://github.com/mosaic-device/mosaic/wiki/Notification-Delivery-Protocol) for [#186](https://github.com/mosaic-device/mosaic/issues/186). The application frame and pairing rules in the [Device Connection Protocol](https://github.com/mosaic-device/mosaic/wiki/Device-Connection-Protocol) still apply.

When publishing, include actions in the page's scope, replace its statement that actions are deferred, and update the generated-envelope size rows in both protocol pages. The existing notification and receipt rows remain useful as legacy frame examples.

## Fields

`events.proto` adds `Notification.actions` at field 7, `notification_action_request` to the device envelope at field 3, and `notification_action_result` to the server envelope at field 5. The additions are compatible with protocol v1. Older peers skip unknown fields and ignore unknown application payloads after `paired`.

- A notification offers zero to two actions. An action has an opaque `action_id` of 1–31 visible ASCII bytes (0x21–0x7e), unique within the notification and unchanged on resend. The order is the display order. Each action includes a label, running text and success text, each 1–47 UTF-8 bytes. These strings contain no ASCII controls, including NUL and DEL. The integration supplies them. `requires_confirmation` defaults to false.
- A request carries the same notification ID and action ID the server sent, plus a device-generated request ID of exactly 32 lowercase ASCII hexadecimal digits. Generate a fresh request ID for each new attempt. Copy all three IDs unchanged when replaying an attempt.
- A result echoes all three IDs. `SUCCEEDED` uses the descriptor's success text. `FAILED_RETRYABLE` and `FAILED_FINAL` carry a plain-text reason of 1–95 UTF-8 bytes with the same character rules as the action label. Success carries no reason. An omitted or unknown outcome or a malformed result cannot signal success or authorize a new attempt.

The server must validate lengths and count before sending because the C# bindings do not enforce nanopb options. String limits above exclude nanopb's terminating NUL. A notification whose action fields fail validation is invalid under the existing receipt rules. An undecodable frame is dropped under the existing decode rules. The generated maximum envelope sizes are 135 bytes from the device and 1,640 bytes from the server. The fixed limits are 512 and 4,096 bytes respectively.

[GitHub Integration §§5–7](https://github.com/mosaic-device/mosaic/wiki/GitHub-Integration#5-what-becomes-a-notification) uses one action on review requests, with the label “Approve,” running text “Approving…” and success text “Approved ✓.” Approve takes two presses within 10 seconds. Failed CI has no action in M4.

## Ordering and recovery

1. Action requests and results travel only after `paired`. The server checks that the authenticated device is entitled to act on the notification and that the action was offered. Provider credentials and targets come from server-side records. For an unknown or unauthorized target, return the same final failure so the response does not reveal whether the target exists. A request without valid correlation IDs is discarded. The notification receipt still confirms storage and can clear pending delivery independently of action availability.
2. Allow one execution in flight per notification. Scope request IDs to the authenticated device. A repeated request ID with the same notification and action joins the in-flight operation or returns the recorded result. Reusing a request ID for a different tuple is invalid. Reject a distinct attempt competing with an active one as retryable without queuing it.
3. The device waits up to 15 seconds from sending a request, measured on a monotonic clock. The receipt deadline and the confirmation window are independent. On timeout or connection loss, leave the running state and show that the result could not be confirmed. Going Back or losing the connection does not cancel accepted work. Ignore results that no longer match the active attempt.
4. Recovery after a lost result is user-initiated and replays the same request ID. A result marked retryable allows a new attempt with a new ID. Require the usual confirmation for each new attempt that needs it. No background retry runs an action.
5. The server records accepted attempts before the provider operation and retains enough state to recognize a replay while the action is available. An expired or unavailable action cannot be executed. After a restart or an ambiguous provider response, reconcile the provider's current state before repeating a write. For GitHub Approve, a review already submitted by the owner counts as success, including when several of the owner's devices received the review request.

The result reason is user-facing copy from the integration. Use bounded messages for the failure cases in GitHub Integration §6, including a retryable reason for a transient connection failure when another attempt is safe. The WebSocket sender rejects a malformed result before encoding it. Provider responses and exception text are unsuitable as display reasons.

[#190](https://github.com/mosaic-device/mosaic/issues/190) supplies the live action descriptor, [#191](https://github.com/mosaic-device/mosaic/issues/191) implements server execution and replay handling, and [#194](https://github.com/mosaic-device/mosaic/issues/194) implements the device interaction. Publish this addition to the Wiki after backend and firmware review.

## ESP32-P4 stack verification

Build a separate diagnostic image with `python scripts/firmware.py -B build/186-stack -D MOSAIC_CONNECTION_STACK_TRACE=ON build`. On the board, pair over TLS and send the `notification_full_actions` frame from the golden fixtures on the paired test session. Confirm that the incoming view opens, then select View to render the detail. After a reconnect, repeat with a different 63-byte notification ID so the device renders it again. Record the lowest logged watermark for each of the WebSocket, connection, and UI tasks, including the UI readings from both views. The option is off in ordinary builds. CI's firmware build and the host stack estimate do not measure those runtime watermarks.

Label the UI readings as the #186 baseline for the incoming and detail views. [#194](https://github.com/mosaic-device/mosaic/issues/194) adds the action buttons and running and result states. Repeat the UI-task measurement in #194 while rendering the buttons and exercising those states on the board.
