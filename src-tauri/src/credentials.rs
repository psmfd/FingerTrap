//! Shell-owned credential storage (ADR-0022).
//!
//! The Rust shell is the only durable holder of provider tokens: it is the
//! signed binary macOS Keychain ACLs bind to, so grants survive updates once
//! N-2 signing lands, and the one identity the operator's trust decision is
//! about. Tokens reach the .NET sidecar only as a `credentials/set` JSON-RPC
//! *notification* written into its stdin — notifications have no response
//! frame, and sidecar stdout is relayed wholesale to the WebView, so no
//! secret-bearing frame can ever travel toward the WebView.
//!
//! Fail-closed: if the platform store is unavailable (headless Linux without
//! a Secret Service is the realistic case), status reports
//! `store-unavailable` and nothing is ever written to a plaintext fallback.

use keyring::v1::Entry;
use serde::Serialize;
use std::sync::{Mutex, MutexGuard};
use tauri::{AppHandle, Manager};
use zeroize::Zeroizing;

use crate::sidecar::SidecarState;

/// Keychain service name — the app identifier, so items are recognizably
/// FingerTrap's in Keychain Access / Credential Manager / seahorse.
const SERVICE: &str = "dev.fingertrap.app";

/// The only providers a token may be stored for. A typo'd provider must be
/// an error, not a stranded keychain item (same posture as ADR-0013's
/// unrecognized pane kind).
const PROVIDERS: [&str; 2] = ["github", "ado"];

/// Fine-grained PATs and ADO PATs are well under this; anything larger is
/// not a token.
const MAX_TOKEN_LEN: usize = 512;

/// Serialize each provider's store mutations and status reads across WebViews.
/// Separate locks let the other provider proceed during a Keychain prompt.
#[derive(Default)]
pub(crate) struct CredentialActions([Mutex<()>; PROVIDERS.len()]);

impl CredentialActions {
    fn lock(&self, provider: &str) -> Result<MutexGuard<'_, ()>, String> {
        let index = PROVIDERS
            .iter()
            .position(|name| *name == provider)
            .ok_or_else(|| {
                format!(
                    "unknown provider '{provider}'; expected one of: {}",
                    PROVIDERS.join(", ")
                )
            })?;
        self.0[index]
            .lock()
            .map_err(|_| "credential worker failed".into())
    }
}

fn entry_for(provider: &str) -> Result<Entry, String> {
    // Error text from keyring never contains the secret; safe to surface.
    Entry::new(SERVICE, provider).map_err(|e| format!("credential store error: {e}"))
}

/// Builds the `credentials/set` notification frame (ADR-0002 framing).
/// `None` clears the provider sidecar-side.
fn credentials_frame(provider: &str, token: Option<&str>) -> Zeroizing<Vec<u8>> {
    #[derive(Serialize)]
    struct Params<'a> {
        provider: &'a str,
        token: Option<&'a str>,
    }

    // Borrow the token. Reserve for worst-case JSON escaping (six bytes per
    // input byte) so growth cannot leave a plaintext copy in freed memory.
    let mut body = Zeroizing::new(Vec::with_capacity(
        128 + 6 * (provider.len() + token.map_or(0, str::len)),
    ));
    body.extend_from_slice(br#"{"jsonrpc":"2.0","method":"credentials/set","params":"#);
    serde_json::to_writer(&mut *body, &Params { provider, token })
        .expect("serializing credential strings into memory");
    body.push(b'}');
    let header = format!("Content-Length: {}\r\n\r\n", body.len());
    let mut frame = Zeroizing::new(Vec::with_capacity(header.len() + body.len()));
    frame.extend_from_slice(header.as_bytes());
    frame.extend_from_slice(&body);
    frame
}

/// Operator-command path (save/clear): marks the provider operator-owned so
/// an in-flight async preload can never overwrite this write (#105).
fn push_to_sidecar(
    state: &SidecarState,
    provider: &str,
    token: Option<&str>,
) -> Result<(), String> {
    let frame = credentials_frame(provider, token);
    // Never log the frame or attach it to an error — the token is inside it.
    state
        .write_credential_override(provider, &frame)
        .map_err(|_| "failed to deliver credential to sidecar".to_string())
}

/// Only a confirmed pre-write failure permits retrying an earlier deletion.
/// Never send the underlying Keychain or delivery error to the WebView.
#[derive(Debug, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum SaveFailure {
    NotStored,
    DeliveryFailed,
    Unknown,
}

#[tauri::command]
pub async fn credential_save(
    app: AppHandle,
    provider: String,
    token: String,
) -> Result<(), SaveFailure> {
    let token = Zeroizing::new(token);
    tauri::async_runtime::spawn_blocking(move || {
        let state = app.state::<SidecarState>();
        let _action = state
            .credential_actions
            .lock(&provider)
            .map_err(|_| SaveFailure::NotStored)?;
        save(&state, &provider, &token, || {
            entry_for(&provider)?
                .set_password(&token)
                .map_err(|_| "credential store failed".to_string())
        })
    })
    .await
    .map_err(|_| SaveFailure::Unknown)?
}

fn save(
    state: &SidecarState,
    provider: &str,
    token: &str,
    store: impl FnOnce() -> Result<(), String>,
) -> Result<(), SaveFailure> {
    if token.is_empty() || token.len() > MAX_TOKEN_LEN || token.chars().any(char::is_control) {
        return Err(SaveFailure::NotStored);
    }
    store().map_err(|_| SaveFailure::NotStored)?;
    // A pending delivery-only clear can still remove the old sidecar token.
    push_to_sidecar(state, provider, Some(token)).map_err(|_| SaveFailure::DeliveryFailed)?;
    state.set_pending_clear(provider, false);
    Ok(())
}

/// Remove a credential, or retry only its pending sidecar delivery.
#[tauri::command]
pub async fn credential_clear(
    app: AppHandle,
    provider: String,
    retry_delivery: Option<bool>,
) -> Result<(), String> {
    tauri::async_runtime::spawn_blocking(move || {
        clear(
            &app.state::<SidecarState>(),
            provider,
            retry_delivery.unwrap_or(false),
        )
    })
    .await
    .map_err(|_| "credential worker failed".to_string())?
}

fn clear(state: &SidecarState, provider: String, retry_delivery: bool) -> Result<(), String> {
    let _action = state.credential_actions.lock(&provider)?;
    if retry_delivery {
        if !state.has_pending_clear(&provider) {
            return Ok(());
        }
    } else {
        match entry_for(&provider)?.delete_credential() {
            Ok(()) => {}
            // Already absent is success — same idempotency contract as pty/kill.
            Err(keyring::v1::Error::NoEntry) => {}
            Err(e) => return Err(format!("credential store error: {e}")),
        }
    }
    let delivery = push_to_sidecar(state, &provider, None);
    state.set_pending_clear(&provider, delivery.is_err());
    delivery
}

/// Secret-free store state and pending delivery for the current sidecar.
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct CredentialStatus {
    store: &'static str,
    retry_clear: bool,
}

#[tauri::command]
pub async fn credential_status(
    app: AppHandle,
    provider: String,
) -> Result<CredentialStatus, String> {
    tauri::async_runtime::spawn_blocking(move || status(&app.state::<SidecarState>(), &provider))
        .await
        .map_err(|_| "credential worker failed".to_string())?
}

fn status(state: &SidecarState, provider: &str) -> Result<CredentialStatus, String> {
    let _action = state.credential_actions.lock(provider)?;
    let store = match entry_for(provider).map(|entry| entry.get_password()) {
        Ok(Ok(secret)) => {
            drop(Zeroizing::new(secret));
            "configured"
        }
        Ok(Err(keyring::v1::Error::NoEntry)) => "not-configured",
        _ => "store-unavailable",
    };
    Ok(CredentialStatus {
        store,
        retry_clear: state.has_pending_clear(provider),
    })
}

/// Called after (re)spawn: push every stored credential into the fresh
/// sidecar. The sidecar holds tokens in memory only, so a respawn starts
/// empty until this runs.
///
/// Must never run on the setup/main-thread path: `get_password` can block
/// on a modal keychain ACL prompt (ad-hoc dev builds re-trigger it on every
/// rebuild), and a pending prompt must not stall window/pane bring-up
/// (#105). The status panel already renders the not-configured state, so a
/// late credential arrival is just a snapshot refresh.
pub fn preload_into_sidecar(state: &SidecarState) {
    for provider in PROVIDERS {
        let entry = match entry_for(provider) {
            Ok(entry) => entry,
            Err(e) => {
                eprintln!("credential preload skipped ({provider}): {e}");
                continue;
            }
        };
        match entry.get_password() {
            Ok(secret) => {
                let secret = Zeroizing::new(secret);
                let frame = credentials_frame(provider, Some(&secret));
                // Preload defers to any operator save/clear that beat it
                // here; never log the frame — the token is inside it.
                if let Err(e) = state.write_credential_preload(provider, &frame) {
                    eprintln!("credential preload failed ({provider}): {e}");
                }
            }
            Err(keyring::v1::Error::NoEntry) => {}
            Err(e) => {
                // Store unavailable (e.g. no Secret Service): fail closed and
                // loud, feature degrades to not-configured sidecar-side.
                eprintln!("credential preload skipped ({provider}): {e}");
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn credential_frame_preserves_byte_length_escaping_and_null() {
        let long = "\"".repeat(MAX_TOKEN_LEN);
        for token in [None, Some("synthetic-λ\\\""), Some(long.as_str())] {
            let frame = credentials_frame("ado", token);
            let (header, body) = std::str::from_utf8(&frame)
                .unwrap()
                .split_once("\r\n\r\n")
                .unwrap();
            assert_eq!(header, format!("Content-Length: {}", body.len()));
            let parsed: serde_json::Value = serde_json::from_str(body).unwrap();
            assert_eq!(
                parsed,
                serde_json::json!({
                    "jsonrpc": "2.0", "method": "credentials/set",
                    "params": {"provider": "ado", "token": token}
                })
            );
        }
    }

    #[test]
    fn save_failures_expose_only_the_stage() {
        let state = SidecarState::default();
        state.set_pending_clear("ado", true);
        let error = save(
            &state,
            "github",
            "synthetic",
            || Err("private error".into()),
        )
        .unwrap_err();
        assert_eq!(serde_json::to_value(error).unwrap(), "notStored");
        assert_eq!(
            serde_json::to_value(SaveFailure::DeliveryFailed).unwrap(),
            "deliveryFailed"
        );
        assert_eq!(
            serde_json::to_value(SaveFailure::Unknown).unwrap(),
            "unknown"
        );
        assert_eq!(
            save(&state, "github", "", || panic!(
                "invalid token reached store"
            )),
            Err(SaveFailure::NotStored)
        );
        assert!(state.has_pending_clear("ado"));
        assert!(!state.has_pending_clear("github"));
    }

    #[test]
    fn failed_replacement_delivery_keeps_old_retry_provider_scoped() {
        let state = SidecarState::default();
        state.set_pending_clear("github", true);
        state.set_pending_clear("ado", true);

        // No running child, so the delivery fails after the simulated durable save.
        assert_eq!(
            save(&state, "github", "synthetic-test-value", || Ok(())),
            Err(SaveFailure::DeliveryFailed)
        );
        assert!(state.has_pending_clear("github"));
        assert!(state.has_pending_clear("ado"));

        assert!(clear(&state, "github".into(), true).is_err());
        assert!(state.has_pending_clear("github"));
        // A delivery retry without pending state stays a no-op.
        state.set_pending_clear("github", false);
        assert!(clear(&state, "github".into(), true).is_ok());
        assert!(state.has_pending_clear("ado"));
    }
}
