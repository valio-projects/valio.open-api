//! Encoding for raw OpenAPI path values shared by generated Reqwest operations.

use std::fmt::Display;

/// Encodes each value as UTF-8 independently of the schema's prefix and collection separator.
pub(super) fn segment<T: Display>(values: impl IntoIterator<Item = T>, prefix: &str, separator: &str) -> String {
    const HEX: &[u8; 16] = b"0123456789ABCDEF";
    let mut encoded = prefix.to_owned();
    for (index, value) in values.into_iter().enumerate() {
        if index != 0 {
            encoded.push_str(separator);
        }
        for byte in value.to_string().bytes() {
            match byte {
                b'A'..=b'Z' | b'a'..=b'z' | b'0'..=b'9' | b'-' | b'_' | b'~' => encoded.push(char::from(byte)),
                b'.' if separator != "." => encoded.push('.'),
                _ => {
                    encoded.push('%');
                    encoded.push(char::from(HEX[usize::from(byte >> 4)]));
                    encoded.push(char::from(HEX[usize::from(byte & 15)]));
                }
            }
        }
    }
    encoded
}

/// Sends dot-only path segments through Reqwest's normal invalid-URL handling.
pub(super) fn url(base_url: &str, path: String) -> String {
    // URL parsers consume these segments before the HTTP request is dispatched.
    // Inspect the assembled segment so e.g. a dot in a filename remains valid.
    if path.split('/').any(|part| {
        matches!(part, "." | "..")
            || part.eq_ignore_ascii_case("%2e")
            || part.eq_ignore_ascii_case(".%2e")
            || part.eq_ignore_ascii_case("%2e.")
            || part.eq_ignore_ascii_case("%2e%2e")
    }) {
        return String::new();
    }
    format!("{}/{}", base_url.trim_end_matches('/'), path)
}
