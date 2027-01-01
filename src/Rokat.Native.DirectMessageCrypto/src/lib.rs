use std::ffi::{CString, c_char, c_void};
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::slice;

use base64::{Engine, engine::general_purpose::STANDARD_NO_PAD};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use vodozemac::olm::{Account, AccountPickle, OlmMessage, Session, SessionConfig, SessionPickle};
use vodozemac::{Curve25519PublicKey, Ed25519PublicKey, Ed25519Signature};

const PROTOCOL: &str = "olm-v1";
const PREKEY_SIGNATURE_DOMAIN: &str = "rokat.direct-message.prekey.v1";

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Request {
    protocol: String,
    operation: String,
    account_state: Option<String>,
    session_state: Option<String>,
    one_time_key_count: Option<usize>,
    recipient_identity: Option<PublicIdentity>,
    recipient_pre_key: Option<PreKey>,
    is_fallback: Option<bool>,
    sender_identity_key: Option<String>,
    plaintext: Option<String>,
    message_type: Option<u8>,
    ciphertext: Option<String>,
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
struct PublicIdentity {
    curve25519_identity_key: String,
    ed25519_identity_key: String,
}

#[derive(Deserialize, Serialize, Clone)]
#[serde(rename_all = "camelCase")]
struct PreKey {
    key_id: String,
    public_key: String,
    signature: String,
}

#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct AccountState {
    account_pickle: Value,
    published_one_time_keys: Vec<String>,
    fallback_key: Option<PreKey>,
}

fn result(payload: Value) -> Vec<u8> {
    serde_json::to_vec(&json!({ "success": true, "payload": payload }))
        .unwrap_or_else(|_| b"{\"success\":false,\"errorCode\":\"serialization_error\"}".to_vec())
}

fn error(code: &'static str) -> Vec<u8> {
    serde_json::to_vec(&json!({ "success": false, "errorCode": code }))
        .unwrap_or_else(|_| b"{\"success\":false,\"errorCode\":\"serialization_error\"}".to_vec())
}

fn state_from_account(account: Account, tracked: Vec<String>, fallback_key: Option<PreKey>) -> Result<String, &'static str> {
    let state = AccountState {
        account_pickle: serde_json::to_value(account.pickle()).map_err(|_| "serialization_error")?,
        published_one_time_keys: tracked,
        fallback_key,
    };
    serde_json::to_string(&state).map_err(|_| "serialization_error")
}

fn account_from_state(value: &str) -> Result<(Account, Vec<String>, Option<PreKey>), &'static str> {
    let state: AccountState = serde_json::from_str(value).map_err(|_| "invalid_account_state")?;
    let pickle: AccountPickle = serde_json::from_value(state.account_pickle).map_err(|_| "invalid_account_state")?;
    Ok((Account::from_pickle(pickle), state.published_one_time_keys, state.fallback_key))
}

fn session_state(session: &Session) -> Result<String, &'static str> {
    serde_json::to_string(&session.pickle()).map_err(|_| "serialization_error")
}

fn session_from_state(value: &str) -> Result<Session, &'static str> {
    let pickle: SessionPickle = serde_json::from_str(value).map_err(|_| "invalid_session_state")?;
    Ok(Session::from_pickle(pickle))
}

fn signed_prekey_message(kind: &str, key_id: &str, public_key: &str, identity: &PublicIdentity) -> Vec<u8> {
    format!(
        "{PREKEY_SIGNATURE_DOMAIN}\n{kind}\n{}\n{}\n{key_id}\n{public_key}",
        identity.curve25519_identity_key, identity.ed25519_identity_key
    )
    .into_bytes()
}

fn public_identity(account: &Account) -> PublicIdentity {
    let keys = account.identity_keys();
    PublicIdentity {
        curve25519_identity_key: keys.curve25519.to_base64(),
        ed25519_identity_key: keys.ed25519.to_base64(),
    }
}

fn make_prekey(account: &Account, identity: &PublicIdentity, kind: &str, key_id: String, key: Curve25519PublicKey) -> Value {
    let public_key = key.to_base64();
    let signature = account.sign(signed_prekey_message(kind, &key_id, &public_key, identity)).to_base64();
    json!({ "keyId": key_id, "publicKey": public_key, "signature": signature })
}

fn publish_bundle(
    mut account: Account,
    mut tracked: Vec<String>,
    mut stored_fallback: Option<PreKey>,
    count: usize,
    discard_previous_fallback: bool,
) -> Result<Vec<u8>, &'static str> {
    if count > 32 {
        return Err("invalid_key_count");
    }

    account.generate_one_time_keys(count);
    let identity = public_identity(&account);
    let one_time_keys = account.one_time_keys();
    let mut published = Vec::with_capacity(one_time_keys.len());
    for (key_id, key) in one_time_keys {
        let key_id = format!("otk:{}", key_id.to_base64());
        tracked.push(key.to_base64());
        published.push(make_prekey(&account, &identity, "one-time", key_id, key));
    }

    if discard_previous_fallback {
        while account.forget_fallback_key() {}
        stored_fallback = None;
    }
    if stored_fallback.is_none() {
        account.generate_fallback_key();
        if discard_previous_fallback {
            while account.forget_fallback_key() {}
        }
        stored_fallback = account.fallback_key().into_iter().next().map(|(id, key)| {
            serde_json::from_value(make_prekey(&account, &identity, "fallback",
                format!("fallback:{}", id.to_base64()), key)).ok()
        }).flatten();
    }
    let fallback = serde_json::to_value(stored_fallback.as_ref().ok_or("fallback_key_unavailable")?)
        .map_err(|_| "serialization_error")?;
    account.mark_keys_as_published();

    let account_state = state_from_account(account, tracked, stored_fallback)?;
    Ok(result(json!({
        "identity": identity,
        "fallbackKey": fallback,
        "oneTimeKeys": published,
        "accountState": account_state
    })))
}

fn verify_prekey(identity: &PublicIdentity, prekey: &PreKey, kind: &str) -> Result<Curve25519PublicKey, &'static str> {
    let signer = Ed25519PublicKey::from_base64(&identity.ed25519_identity_key).map_err(|_| "invalid_identity_key")?;
    let signature = Ed25519Signature::from_base64(&prekey.signature).map_err(|_| "invalid_prekey_signature")?;
    signer.verify(&signed_prekey_message(kind, &prekey.key_id, &prekey.public_key, identity), &signature)
        .map_err(|_| "invalid_prekey_signature")?;
    Curve25519PublicKey::from_base64(&prekey.public_key).map_err(|_| "invalid_prekey")
}

fn dispatch(request: Request) -> Result<Vec<u8>, &'static str> {
    if request.protocol != PROTOCOL {
        return Err("unsupported_protocol");
    }

    match request.operation.as_str() {
        "createAccount" => publish_bundle(Account::new(), Vec::new(), None, request.one_time_key_count.unwrap_or(32), false),
        "replenishKeys" => {
            let (account, tracked, fallback) = account_from_state(request.account_state.as_deref().ok_or("missing_account_state")?)?;
            publish_bundle(account, tracked, fallback, request.one_time_key_count.unwrap_or(32), false)
        }
        "resetPreKeys" => {
            let (mut account, tracked, _) = account_from_state(request.account_state.as_deref().ok_or("missing_account_state")?)?;
            for key in tracked {
                let key = Curve25519PublicKey::from_base64(&key).map_err(|_| "invalid_account_state")?;
                let _ = account.remove_one_time_key(key);
            }
            while account.forget_fallback_key() {}
            publish_bundle(account, Vec::new(), None, request.one_time_key_count.unwrap_or(32), true)
        }
        "createOutboundSession" => {
            let (account, tracked, fallback) = account_from_state(request.account_state.as_deref().ok_or("missing_account_state")?)?;
            let identity = request.recipient_identity.ok_or("missing_recipient_identity")?;
            let prekey = request.recipient_pre_key.ok_or("missing_recipient_prekey")?;
            let kind = if request.is_fallback.unwrap_or(false) { "fallback" } else { "one-time" };
            let identity_key = Curve25519PublicKey::from_base64(&identity.curve25519_identity_key).map_err(|_| "invalid_identity_key")?;
            let one_time_key = verify_prekey(&identity, &prekey, kind)?;
            let mut session = account.create_outbound_session(SessionConfig::version_1(), identity_key, one_time_key)
                .map_err(|_| "session_creation_failed")?;
            let message = session.encrypt(request.plaintext.as_deref().ok_or("missing_plaintext")?)
                .map_err(|_| "encryption_failed")?;
            let message_type = match message {
                OlmMessage::PreKey(_) => 0,
                OlmMessage::Normal(_) => 1,
            };
            let session_id = session.session_id();
            let (_, bytes) = message.to_parts();
            let ciphertext = STANDARD_NO_PAD.encode(bytes);
            let state = session_state(&session)?;
            let account_state = state_from_account(account, tracked, fallback)?;
            Ok(result(json!({
                "messageType": message_type,
                "ciphertext": ciphertext,
                "sessionId": session_id,
                "sessionState": state,
                "accountState": account_state
            })))
        }
        "createInboundSession" => {
            let (mut account, mut tracked, fallback) = account_from_state(request.account_state.as_deref().ok_or("missing_account_state")?)?;
            let sender = Curve25519PublicKey::from_base64(request.sender_identity_key.as_deref().ok_or("missing_sender_identity")?)
                .map_err(|_| "invalid_identity_key")?;
            let bytes = STANDARD_NO_PAD.decode(request.ciphertext.as_deref().ok_or("missing_ciphertext")?)
                .map_err(|_| "invalid_ciphertext")?;
            let prekey = match OlmMessage::from_parts(0, &bytes).map_err(|_| "invalid_ciphertext")? {
                OlmMessage::PreKey(message) => message,
                OlmMessage::Normal(_) => return Err("invalid_ciphertext"),
            };
            let inbound = account.create_inbound_session(SessionConfig::version_1(), sender, &prekey)
                .map_err(|_| "session_creation_failed")?;
            tracked.retain(|key| key != &prekey.one_time_key().to_base64());
            let session_id = inbound.session.session_id();
            let plaintext = String::from_utf8(inbound.plaintext).map_err(|_| "invalid_plaintext")?;
            let session_state = session_state(&inbound.session)?;
            let account_state = state_from_account(account, tracked, fallback)?;
            Ok(result(json!({ "plaintext": plaintext, "sessionId": session_id, "sessionState": session_state, "accountState": account_state })))
        }
        "encrypt" => {
            let mut session = session_from_state(request.session_state.as_deref().ok_or("missing_session_state")?)?;
            let message = session.encrypt(request.plaintext.as_deref().ok_or("missing_plaintext")?)
                .map_err(|_| "encryption_failed")?;
            let message_type = match message {
                OlmMessage::PreKey(_) => 0,
                OlmMessage::Normal(_) => 1,
            };
            let session_id = session.session_id();
            let (_, bytes) = message.to_parts();
            let ciphertext = STANDARD_NO_PAD.encode(bytes);
            let state = session_state(&session)?;
            Ok(result(json!({ "messageType": message_type, "ciphertext": ciphertext, "sessionId": session_id, "sessionState": state })))
        }
        "decrypt" => {
            let mut session = session_from_state(request.session_state.as_deref().ok_or("missing_session_state")?)?;
            let message_type = request.message_type.ok_or("missing_message_type")?;
            if message_type != 0 && message_type != 1 {
                return Err("invalid_message_type");
            }
            let bytes = STANDARD_NO_PAD.decode(request.ciphertext.as_deref().ok_or("missing_ciphertext")?)
                .map_err(|_| "invalid_ciphertext")?;
            let message = OlmMessage::from_parts(message_type.into(), &bytes).map_err(|_| "invalid_ciphertext")?;
            if (message_type == 0) != matches!(&message, OlmMessage::PreKey(_)) {
                return Err("message_type_mismatch");
            }
            let plaintext = session.decrypt(&message).map_err(|_| "decryption_failed")?;
            let plaintext = String::from_utf8(plaintext).map_err(|_| "invalid_plaintext")?;
            let session_id = session.session_id();
            let state = session_state(&session)?;
            Ok(result(json!({ "plaintext": plaintext, "sessionId": session_id, "sessionState": state })))
        }
        _ => Err("unknown_operation"),
    }
}

/// Processes one UTF-8 JSON request and returns a heap-allocated UTF-8 JSON response.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn rdm_process_json(input: *const u8, input_length: usize, output: *mut *mut u8, output_length: *mut usize) -> i32 {
    if input.is_null() || output.is_null() || output_length.is_null() || input_length > 1_048_576 {
        return -1;
    }

    let response = catch_unwind(AssertUnwindSafe(|| {
        let bytes = unsafe { slice::from_raw_parts(input, input_length) };
        match serde_json::from_slice::<Request>(bytes) {
            Ok(request) => dispatch(request).unwrap_or_else(error),
            Err(_) => error("invalid_request"),
        }
    })).unwrap_or_else(|_| error("internal_error"));

    let response = CString::new(response).unwrap_or_else(|_| CString::new("{\"success\":false,\"errorCode\":\"serialization_error\"}").unwrap());
    unsafe {
        output.write(response.as_ptr().cast_mut().cast());
        output_length.write(response.as_bytes().len());
    }
    let _ = response.into_raw();
    0
}

/// Releases the response buffer allocated by `rdm_process_json`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn rdm_free(memory: *mut c_void) {
    if memory.is_null() {
        return;
    }
    unsafe { drop(CString::from_raw(memory.cast::<c_char>())) };
}
