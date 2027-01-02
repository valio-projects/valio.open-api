//! Standalone regression cases for the same Rust module embedded into generated clients.

#[path = "../../../src/ValIO.Generators.Rust/RuntimeSources/valio_path.rs"]
mod valio_path;

use valio_path::{segment, url};

#[test]
fn raw_values_are_encoded_once_without_changing_the_template() {
    let raw = "a/b ?#%2F,+=&é🔑";
    let escaped = segment(std::iter::once(&raw), "", ",");
    assert_eq!(escaped, "a%2Fb%20%3F%23%252F%2C%2B%3D%26%C3%A9%F0%9F%94%91");
    let path = format!("assets/%2F/{escaped}/{escaped}.json");
    let expected = format!("https://example.test/api/{path}");
    assert_eq!(url("https://example.test/api/", path), expected);
}

#[test]
fn style_punctuation_is_added_after_each_value_is_encoded() {
    assert_eq!(segment(["a.b", "c"], ".", "."), ".a%2Eb.c");
    assert_eq!(segment(["a", "b", "c"], ".", "."), ".a.b.c");
    let values = ["one,two", "three.four", "five;six", "a/b"];
    assert_eq!(segment(&values, "", ","), "one%2Ctwo,three.four,five%3Bsix,a%2Fb");
    assert_eq!(segment(&values, ".", "."), ".one%2Ctwo.three%2Efour.five%3Bsix.a%2Fb");
    assert_eq!(segment(&[11, 42], ";asset%20id=", ";asset%20id="), ";asset%20id=11;asset%20id=42");
    assert_eq!(segment(std::iter::once(&true), "", ","), "true");
}

#[test]
fn repeated_simple_arrays_keep_the_commas_outside_the_escaped_items() {
    let encoded = segment(["a/b", "?", "#", "%", "literal,comma"], "", ",");
    let path = format!("assets/{encoded}/{encoded}");
    assert_eq!(
        url("https://example.test", path),
        "https://example.test/assets/a%2Fb,%3F,%23,%25,literal%2Ccomma/a%2Fb,%3F,%23,%25,literal%2Ccomma"
    );
}

#[test]
fn a_dot_only_component_cannot_select_another_resource() {
    for path in ["items/.", "items/../info", "items/.%2E", "items/%2e.", "items/%2E%2e", "items/%2e"] {
        assert!(url("https://example.test", path.to_owned()).is_empty());
    }
    let label = segment(["."], ".", ".");
    assert!(url("https://example.test", format!("items/{label}")).is_empty());
    assert_eq!(url("https://example.test", "items/.a%2Eb.c".to_owned()), "https://example.test/items/.a%2Eb.c");
    assert_eq!(url("https://example.test", "items/v1.2".to_owned()), "https://example.test/items/v1.2");
}
