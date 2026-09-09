use encoding_rs::{GBK, WINDOWS_1252};
use serde_json::Value;

pub(crate) fn zlib_store(data: &[u8]) -> Vec<u8> {
    let mut out = Vec::with_capacity(data.len() + (data.len() / 65_535 + 1) * 5 + 6);
    out.extend_from_slice(&[0x78, 0x01]);
    if data.is_empty() {
        out.extend_from_slice(&[0x01, 0x00, 0x00, 0xFF, 0xFF]);
    } else {
        let mut offset = 0usize;
        while offset < data.len() {
            let chunk_len = (data.len() - offset).min(65_535);
            let final_block = offset + chunk_len >= data.len();
            out.push(if final_block { 0x01 } else { 0x00 });
            let len = chunk_len as u16;
            out.extend_from_slice(&len.to_le_bytes());
            out.extend_from_slice(&(!len).to_le_bytes());
            out.extend_from_slice(&data[offset..offset + chunk_len]);
            offset += chunk_len;
        }
    }
    out.extend_from_slice(&adler32(data).to_be_bytes());
    out
}

fn adler32(data: &[u8]) -> u32 {
    const MOD_ADLER: u32 = 65_521;
    let (mut a, mut b) = (1u32, 0u32);
    for &byte in data {
        a = (a + u32::from(byte)) % MOD_ADLER;
        b = (b + a) % MOD_ADLER;
    }
    (b << 16) | a
}

pub fn sanitize_filename(name: &str) -> String {
    let cleaned: String = name
        .chars()
        .map(|ch| match ch {
            '<' | '>' | ':' | '"' | '/' | '\\' | '|' | '?' | '*' => '_',
            ch if ch.is_control() => '_',
            ch => ch,
        })
        .collect();

    let trimmed = cleaned.trim_matches(|ch| ch == ' ' || ch == '.').trim();
    if trimmed.is_empty() {
        "component".to_string()
    } else {
        trimmed.to_string()
    }
}

pub fn nested_value<'a>(value: &'a Value, path: &[&str]) -> Option<&'a Value> {
    let mut current = value;
    for key in path {
        current = current.get(*key)?;
    }
    Some(current)
}

pub fn value_to_string(value: &Value) -> Option<String> {
    match value {
        Value::String(text) => Some(repair_misdecoded_gbk_text(text)),
        Value::Number(number) => Some(number.to_string()),
        Value::Bool(flag) => Some(flag.to_string()),
        _ => None,
    }
}

pub fn nested_string(value: &Value, path: &[&str]) -> Option<String> {
    nested_value(value, path).and_then(value_to_string)
}

pub fn repair_misdecoded_gbk_text(text: &str) -> String {
    if text.is_empty() || text.chars().any(is_cjk) {
        return text.to_string();
    }

    let mut bytes = Vec::with_capacity(text.len());
    let mut suspicious_count = 0usize;
    for character in text.chars() {
        let Some(byte) = windows_1252_byte(character) else {
            return text.to_string();
        };
        if byte >= 0x80 {
            suspicious_count += 1;
        }
        bytes.push(byte);
    }

    if suspicious_count < 2 {
        return text.to_string();
    }

    let (decoded, _, had_errors) = GBK.decode(&bytes);
    if had_errors || !decoded.chars().any(is_cjk) {
        return text.to_string();
    }

    decoded.into_owned()
}

/// Produces the historical single-byte view that some older Altium writers
/// used for a GBK component storage name. It is only used as a lookup alias;
/// emitted library names remain native Unicode.
pub fn legacy_misdecoded_gbk_text(text: &str) -> String {
    if text.is_empty() || !text.chars().any(is_cjk) {
        return text.to_string();
    }

    let (bytes, _, had_errors) = GBK.encode(text);
    if had_errors {
        return text.to_string();
    }

    let (decoded, _, _) = WINDOWS_1252.decode(&bytes);
    decoded.into_owned()
}

pub fn normalize_pin_name(text: &str) -> String {
    repair_misdecoded_gbk_text(text)
        .chars()
        .map(|character| match character {
            '\u{2010}' | '\u{2011}' | '\u{2012}' | '\u{2013}' | '\u{2014}' | '\u{2212}'
            | '\u{ff0d}' => '-',
            _ => character,
        })
        .collect()
}

/// Altium keeps a code-page-safe footprint lookup key beside the native
/// `%UTF8%` value. Numeric character references make that legacy key stable
/// across Chinese and Western Windows code pages without changing the visible
/// Unicode name.
pub fn ascii_numeric_character_reference(text: &str) -> String {
    let mut encoded = String::with_capacity(text.len());
    for character in text.chars() {
        if character.is_ascii() && character != '\0' && character != '|' {
            encoded.push(character);
        } else {
            encoded.push_str("&#");
            encoded.push_str(&(character as u32).to_string());
            encoded.push(';');
        }
    }
    encoded
}

pub fn decode_ascii_numeric_character_references(text: &str) -> String {
    let mut decoded = String::with_capacity(text.len());
    let mut rest = text;
    while let Some(marker) = rest.find("&#") {
        decoded.push_str(&rest[..marker]);
        let candidate = &rest[marker + 2..];
        let Some(end) = candidate.find(';') else {
            decoded.push_str(&rest[marker..]);
            return decoded;
        };
        let number = &candidate[..end];
        let hexadecimal = number
            .strip_prefix('x')
            .or_else(|| number.strip_prefix('X'));
        let value = hexadecimal
            .and_then(|value| u32::from_str_radix(value, 16).ok())
            .or_else(|| number.parse::<u32>().ok());
        let Some(character) = value.and_then(char::from_u32) else {
            decoded.push_str(&rest[marker..marker + end + 3]);
            rest = &candidate[end + 1..];
            continue;
        };
        decoded.push(character);
        rest = &candidate[end + 1..];
    }
    decoded.push_str(rest);
    decoded
}

fn windows_1252_byte(character: char) -> Option<u8> {
    match character {
        '\u{20AC}' => Some(0x80),
        '\u{201A}' => Some(0x82),
        '\u{0192}' => Some(0x83),
        '\u{201E}' => Some(0x84),
        '\u{2026}' => Some(0x85),
        '\u{2020}' => Some(0x86),
        '\u{2021}' => Some(0x87),
        '\u{02C6}' => Some(0x88),
        '\u{2030}' => Some(0x89),
        '\u{0160}' => Some(0x8A),
        '\u{2039}' => Some(0x8B),
        '\u{0152}' => Some(0x8C),
        '\u{017D}' => Some(0x8E),
        '\u{2018}' => Some(0x91),
        '\u{2019}' => Some(0x92),
        '\u{201C}' => Some(0x93),
        '\u{201D}' => Some(0x94),
        '\u{2022}' => Some(0x95),
        '\u{2013}' => Some(0x96),
        '\u{2014}' => Some(0x97),
        '\u{02DC}' => Some(0x98),
        '\u{2122}' => Some(0x99),
        '\u{0161}' => Some(0x9A),
        '\u{203A}' => Some(0x9B),
        '\u{0153}' => Some(0x9C),
        '\u{017E}' => Some(0x9E),
        '\u{0178}' => Some(0x9F),
        ch if (ch as u32) <= 0xFF => Some(ch as u8),
        _ => None,
    }
}

fn is_cjk(character: char) -> bool {
    matches!(
        character as u32,
        0x3400..=0x4DBF | 0x4E00..=0x9FFF | 0xF900..=0xFAFF
    )
}

pub fn split_obj_and_mtl(content: &str) -> (String, String) {
    let lines: Vec<&str> = content.lines().collect();
    let mut mtl_lines = Vec::new();
    let mut i = 0usize;

    while i < lines.len() {
        let line = lines[i];
        if line.starts_with("newmtl") {
            mtl_lines.push(line.to_string());
            let mut j = i + 1;
            while j < lines.len() {
                let next_line = lines[j];
                let token = next_line.split_whitespace().next().unwrap_or_default();
                if matches!(
                    token,
                    "newmtl" | "v" | "vt" | "vn" | "f" | "o" | "g" | "s" | "usemtl" | "mtllib"
                ) {
                    break;
                }
                mtl_lines.push(next_line.to_string());
                j += 1;
            }
        }
        i += 1;
    }

    let mut obj_text = lines.join("\n");
    if !obj_text.ends_with('\n') {
        obj_text.push('\n');
    }

    let mut mtl_text = mtl_lines.join("\n");
    if !mtl_text.is_empty() && !mtl_text.ends_with('\n') {
        mtl_text.push('\n');
    }

    (obj_text, mtl_text)
}

#[cfg(test)]
mod tests {
    use super::{
        ascii_numeric_character_reference, decode_ascii_numeric_character_references,
        legacy_misdecoded_gbk_text, normalize_pin_name, repair_misdecoded_gbk_text,
        sanitize_filename, split_obj_and_mtl,
    };

    #[test]
    fn sanitizes_windows_unsafe_characters() {
        assert_eq!(sanitize_filename("A<B>:C*.step"), "A_B__C_.step");
        assert_eq!(sanitize_filename(" .. "), "component");
    }

    #[test]
    fn splits_embedded_mtl_sections() {
        let input = "newmtl body\nKd 0.8 0.8 0.8\nv 0 0 0\nf 1 1 1\n";
        let (obj_text, mtl_text) = split_obj_and_mtl(input);
        assert!(obj_text.contains("v 0 0 0"));
        assert!(mtl_text.contains("newmtl body"));
        assert!(mtl_text.contains("Kd 0.8 0.8 0.8"));
    }

    #[test]
    fn repairs_gbk_text_decoded_as_windows_1252() {
        assert_eq!(
            repair_misdecoded_gbk_text("\u{00b5}\u{00e7}\u{00d7}\u{00e8}"),
            "\u{7535}\u{963b}"
        );
        assert_eq!(repair_misdecoded_gbk_text("10uF"), "10uF");
        assert_eq!(repair_misdecoded_gbk_text("µ"), "µ");
        assert_eq!(repair_misdecoded_gbk_text("电阻"), "电阻");
        assert_eq!(repair_misdecoded_gbk_text("6PINÁ¬½ÓÆ÷"), "6PIN连接器");
        assert_eq!(legacy_misdecoded_gbk_text("6PIN连接器"), "6PINÁ¬½ÓÆ÷");
    }

    #[test]
    fn normalizes_pin_minus_signs_for_altium_legacy_strings() {
        assert_eq!(normalize_pin_name("–IN"), "-IN");
        assert_eq!(normalize_pin_name("V−"), "V-");
        assert_eq!(normalize_pin_name("VCC/GND"), "VCC/GND");
    }

    #[test]
    fn round_trips_code_page_independent_altium_lookup_keys() {
        let encoded = ascii_numeric_character_reference("插件,D12.5xL21mm");
        assert_eq!(encoded, "&#25554;&#20214;,D12.5xL21mm");
        assert_eq!(
            decode_ascii_numeric_character_references(&encoded),
            "插件,D12.5xL21mm"
        );
    }
}
