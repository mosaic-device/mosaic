#include "frames.hpp"

#include "events.pb.h"
#include "pb_decode.h"
#include "pb_encode.h"

#include <algorithm>
#include <type_traits>

namespace mosaic::features::connection {

// Protocol section 6: every generated message must fit its frame limit, so a schema change
// that outgrows one fails the build instead of being cut short on the wire.
static_assert(mosaic_device_v1_DeviceToBackendEnvelope_size <= kSendLimit);
static_assert(mosaic_device_v1_BackendToDeviceEnvelope_size <= kReceiveLimit);
static_assert(sizeof(mosaic_device_v1_DeviceConnect::auth_secret) == kSecretSize);

namespace {
    Reject reject_reason(mosaic_device_v1_ConnectionRejectReason reason) {
        switch (reason) {
        case mosaic_device_v1_ConnectionRejectReason_CONNECTION_REJECT_REASON_MALFORMED_REQUEST:
            return Reject::malformed_request;
        case mosaic_device_v1_ConnectionRejectReason_CONNECTION_REJECT_REASON_UNSUPPORTED_VERSION:
            return Reject::unsupported_version;
        case mosaic_device_v1_ConnectionRejectReason_CONNECTION_REJECT_REASON_CREDENTIAL_REVOKED:
            return Reject::credential_revoked;
        case mosaic_device_v1_ConnectionRejectReason_CONNECTION_REJECT_REASON_SERVER_BUSY:
        case mosaic_device_v1_ConnectionRejectReason_CONNECTION_REJECT_REASON_UNSPECIFIED:
            break;
        }
        // Unspecified, or a reason newer than this firmware (protocol section 4).
        return Reject::server_busy;
    }
} // namespace

size_t encode_connect(std::span<const uint8_t, kSecretSize> secret, std::span<uint8_t> out) {
    mosaic_device_v1_DeviceToBackendEnvelope envelope = mosaic_device_v1_DeviceToBackendEnvelope_init_zero;
    envelope.which_payload = mosaic_device_v1_DeviceToBackendEnvelope_connect_tag;
    envelope.payload.connect.protocol_version = kProtocolVersion;
    std::ranges::copy(secret, envelope.payload.connect.auth_secret);
    pb_ostream_t stream = pb_ostream_from_buffer(out.data(), out.size());
    const bool ok = pb_encode(&stream, mosaic_device_v1_DeviceToBackendEnvelope_fields, &envelope);
    // The envelope holds a copy of the secret; don't leave it on the stack.
    std::ranges::fill(envelope.payload.connect.auth_secret, uint8_t { 0 });
    return ok ? stream.bytes_written : 0;
}

size_t encode_receipt(std::string_view id, notifications::Receipt receipt, std::span<uint8_t> out) {
    mosaic_device_v1_DeviceToBackendEnvelope envelope = mosaic_device_v1_DeviceToBackendEnvelope_init_zero;
    auto& to = envelope.payload.notification_receipt;
    if (id.size() >= sizeof(to.notification_id))
        return 0;
    envelope.which_payload = mosaic_device_v1_DeviceToBackendEnvelope_notification_receipt_tag;
    std::ranges::copy(id, to.notification_id);
    switch (receipt) {
    case notifications::Receipt::stored:
        to.status = mosaic_device_v1_NotificationReceiptStatus_NOTIFICATION_RECEIPT_STATUS_STORED;
        break;
    case notifications::Receipt::duplicate:
        to.status = mosaic_device_v1_NotificationReceiptStatus_NOTIFICATION_RECEIPT_STATUS_DUPLICATE;
        break;
    case notifications::Receipt::invalid:
        to.status = mosaic_device_v1_NotificationReceiptStatus_NOTIFICATION_RECEIPT_STATUS_INVALID;
        break;
    }
    pb_ostream_t stream = pb_ostream_from_buffer(out.data(), out.size());
    return pb_encode(&stream, mosaic_device_v1_DeviceToBackendEnvelope_fields, &envelope) ? stream.bytes_written : 0;
}

size_t encode_action_request(const notifications::ActionRequest& request, std::span<uint8_t> out) {
    mosaic_device_v1_DeviceToBackendEnvelope envelope = mosaic_device_v1_DeviceToBackendEnvelope_init_zero;
    envelope.which_payload = mosaic_device_v1_DeviceToBackendEnvelope_notification_action_request_tag;
    auto& to = envelope.payload.notification_action_request;
    static_assert(sizeof(to.notification_id) == std::tuple_size_v<decltype(request.notification_id)>);
    static_assert(sizeof(to.action_id) == std::tuple_size_v<decltype(request.action_id)>);
    static_assert(sizeof(to.request_id) == std::tuple_size_v<decltype(request.request_id)>);
    if (request.notification_id.back() != '\0' || request.action_id.back() != '\0' || request.request_id.back() != '\0')
        return 0;
    std::ranges::copy(request.notification_id, to.notification_id);
    std::ranges::copy(request.action_id, to.action_id);
    std::ranges::copy(request.request_id, to.request_id);
    pb_ostream_t stream = pb_ostream_from_buffer(out.data(), out.size());
    return pb_encode(&stream, mosaic_device_v1_DeviceToBackendEnvelope_fields, &envelope) ? stream.bytes_written : 0;
}

Reply decode_reply(std::span<const uint8_t> frame) {
    if (frame.size() > kReceiveLimit)
        return { };
    // Holds a full notification and its actions; the caller's stack must allow for it.
    mosaic_device_v1_BackendToDeviceEnvelope envelope = mosaic_device_v1_BackendToDeviceEnvelope_init_zero;
    pb_istream_t stream = pb_istream_from_buffer(frame.data(), frame.size());
    if (!pb_decode(&stream, mosaic_device_v1_BackendToDeviceEnvelope_fields, &envelope))
        return { };
    switch (envelope.which_payload) {
    case mosaic_device_v1_BackendToDeviceEnvelope_paired_tag:
        return { .frame = Frame::paired };
    case mosaic_device_v1_BackendToDeviceEnvelope_pairing_pending_tag: {
        Reply reply { .frame = Frame::pairing_pending };
        const auto& pending = envelope.payload.pairing_pending;
        static_assert(sizeof(pending.code) == sizeof(reply.code));
        std::ranges::copy(pending.code, reply.code.begin());
        // nanopb ends the string within its limit; make sure of it.
        reply.code.back() = '\0';
        reply.expires_in_s = pending.expires_in_seconds;
        return reply;
    }
    case mosaic_device_v1_BackendToDeviceEnvelope_rejected_tag:
        return { .frame = Frame::rejected, .reason = reject_reason(envelope.payload.rejected.reason) };
    case mosaic_device_v1_BackendToDeviceEnvelope_notification_tag: {
        Reply reply { .frame = Frame::notification };
        const auto& from = envelope.payload.notification;
        auto& to = reply.notification;
        notifications::copy_text(to.id, from.id);
        notifications::copy_text(to.source, from.source);
        notifications::copy_text(to.title, from.title);
        notifications::copy_text(to.text, from.text);
        // UNSPECIFIED and values newer than this firmware count as NORMAL.
        to.priority = from.priority == mosaic_device_v1_NotificationPriority_NOTIFICATION_PRIORITY_HIGH
            ? notifications::Priority::high
            : notifications::Priority::normal;
        to.occurred_at = from.occurred_at;
        static_assert(std::extent_v<decltype(from.actions)> == std::tuple_size_v<decltype(to.actions)>);
        to.action_count = from.actions_count;
        for (size_t i = 0; i < to.action_count; ++i) {
            const auto& action = from.actions[i];
            auto& decoded = to.actions[i];
            decoded.id = std::to_array(action.action_id);
            decoded.label = std::to_array(action.label);
            decoded.running_text = std::to_array(action.running_text);
            decoded.success_text = std::to_array(action.success_text);
            decoded.requires_confirmation = action.requires_confirmation;
        }
        return reply;
    }
    case mosaic_device_v1_BackendToDeviceEnvelope_notification_action_result_tag: {
        Reply reply { .frame = Frame::action_result };
        const auto& from = envelope.payload.notification_action_result;
        auto& to = reply.action_result;
        to.notification_id = std::to_array(from.notification_id);
        to.action_id = std::to_array(from.action_id);
        to.request_id = std::to_array(from.request_id);
        to.reason = std::to_array(from.reason);
        switch (from.outcome) {
        case mosaic_device_v1_NotificationActionOutcome_NOTIFICATION_ACTION_OUTCOME_SUCCEEDED:
            to.outcome = notifications::Outcome::succeeded;
            break;
        case mosaic_device_v1_NotificationActionOutcome_NOTIFICATION_ACTION_OUTCOME_FAILED_RETRYABLE:
            to.outcome = notifications::Outcome::failed_retryable;
            break;
        case mosaic_device_v1_NotificationActionOutcome_NOTIFICATION_ACTION_OUTCOME_FAILED_FINAL:
            to.outcome = notifications::Outcome::failed_final;
            break;
        default:
            // Omitted, or newer than this firmware: neither success nor leave to try anew.
            to.outcome = notifications::Outcome::unknown;
            break;
        }
        return reply;
    }
    default:
        // Payloads this firmware doesn't know.
        return { };
    }
}

} // namespace mosaic::features::connection
