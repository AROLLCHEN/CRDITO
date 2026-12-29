use super::*;

// CRDITO submits one symbol and its one linked footprint per transaction,
// including batch exports. Never infer a mapping in an arbitrary multi-part file.
pub(super) fn resolve(
    existing: &PcblibRecordLibrary,
    incoming: &mut PcblibRecordLibrary,
    symbols: &mut [SchlibRecord],
) -> Result<Option<(String, String)>> {
    let ([part], [symbol]) = (incoming.components.as_mut_slice(), symbols) else {
        return Ok(None);
    };
    if !linked(symbol, &part.name) {
        return Ok(None);
    }
    // Prefer a pre-existing exact name to avoid remapping old designs.
    let same = existing
        .components
        .iter()
        .find(|p| p.name.eq_ignore_ascii_case(&part.name));
    let matched = same.into_iter().chain(&existing.components).find(|p| {
        p.name.is_ascii()
            && !p.name.contains(['|', '\r', '\n', '\t'])
            && equivalent(part, &incoming.models, p, &existing.models)
    });
    let target = if let Some(found) = matched {
        found.name.clone()
    } else if same.is_some() {
        // A revised land pattern must not overwrite a shared footprint.
        (2..)
            .map(|n| format!("{}_{}", part.name, n))
            .find(|name| {
                !existing
                    .components
                    .iter()
                    .any(|p| p.name.eq_ignore_ascii_case(name))
            })
            .unwrap()
    } else {
        return Ok(None);
    };
    if part.name != target {
        rewrite(symbol, &part.name, &target)?;
    }
    if matched.is_some() {
        incoming.components.clear();
        incoming.models.clear();
    } else {
        part.name = target.clone();
    }
    Ok(Some((symbol.name.clone(), target)))
}

fn implementation(payload: &[u8], name: &str) -> bool {
    let fields = parse_param_pairs(&schlib_cstring_text(payload));
    param_value(&fields, "RECORD") == Some("45")
        && param_value(&fields, "MODELTYPE").is_some_and(|v| v.eq_ignore_ascii_case("PCBLIB"))
        && param_value(&fields, "MODELNAME").is_some_and(|v| v.eq_ignore_ascii_case(name))
}

pub(super) fn linked(symbol: &SchlibRecord, name: &str) -> bool {
    parse_block_stream(&symbol.data, "symbol").is_ok_and(|blocks| {
        blocks
            .iter()
            .any(|b| b.flags == 0 && implementation(b.payload, name))
    })
}

pub(super) fn rewrite(symbol: &mut SchlibRecord, old: &str, new: &str) -> Result<()> {
    let mut out = SchWriter::default();
    for block in parse_block_stream(&symbol.data, "symbol")? {
        out.write_block(block.flags, |writer| {
            if block.flags != 0 || !implementation(block.payload, old) {
                writer.data.extend_from_slice(block.payload);
                return;
            }
            // Preserve the binary pins, original encodings, unknown fields and
            // the linked library filename. Replace only exact identity fields.
            for (index, field) in block.payload.split(|&b| b == b'|').enumerate() {
                if index > 0 {
                    writer.write_u8(b'|');
                }
                if let Some(eq) = field.iter().position(|&b| b == b'=') {
                    let key = String::from_utf8_lossy(&field[..eq]).to_ascii_uppercase();
                    let key = key.trim_start_matches("%UTF8%");
                    if (key == "MODELNAME" || key.starts_with("MODELDATAFILEENTITY"))
                        && field[eq + 1..].eq_ignore_ascii_case(old.as_bytes())
                    {
                        writer.data.extend_from_slice(&field[..=eq]);
                        writer.data.extend_from_slice(new.as_bytes());
                        continue;
                    }
                }
                writer.data.extend_from_slice(field);
            }
        });
    }
    symbol.data = out.into_inner();
    if !linked(symbol, new) {
        return Err(AppError::Other("unresolved shared footprint".into()));
    }
    Ok(())
}

fn equivalent(
    a: &PcblibComponentRecord,
    am: &[PcblibModelRecord],
    b: &PcblibComponentRecord,
    bm: &[PcblibModelRecord],
) -> bool {
    if a.primitive_count <= 0
        || a.primitive_count != b.primitive_count
        || a.wide_strings != b.wide_strings
        || a.extended != b.extended
    {
        return false;
    }
    let parameters = |p: &PcblibComponentRecord| {
        first_param_block_pairs(&p.parameters, "pattern").map(|mut pairs| {
            pairs.retain(|(k, _)| {
                !k.eq_ignore_ascii_case("PATTERN") && !k.eq_ignore_ascii_case("DESCRIPTION")
            });
            pairs
        })
    };
    let (Ok(ap), Ok(bp)) = (parameters(a), parameters(b)) else {
        return false;
    };
    if ap != bp {
        return false;
    }
    let (Some((a, ma)), Some((b, mb))) = (geometry(a, am), geometry(b, bm)) else {
        return false;
    };
    a == b && ma == mb
}

// Drop only the leading pattern name and the generated ID/name of an embedded
// STEP body. All primitive bytes (including pad numbers, slots, masks, copper,
// layers and silk), body placement and embedded model content must agree.
fn geometry<'a>(
    part: &PcblibComponentRecord,
    models: &'a [PcblibModelRecord],
) -> Option<(Vec<u8>, Option<&'a [u8]>)> {
    let mut offset = 0;
    read_block(&part.data, &mut offset, "name").ok()?;
    let data = &part.data[offset..];
    let marker = b"|MODELID=";
    let Some(pos) = data.windows(marker.len()).position(|w| w == marker) else {
        return Some((data.to_vec(), None));
    };
    // The generated format ends with a single type-12 body. Don't guess for
    // foreign or multi-body formats.
    let start = data[..pos].windows(10).rposition(|w| w == b"|V7_LAYER=")?;
    let body = start.checked_sub(27)?;
    if data[body] != 12 {
        return None;
    }
    let mut end = body + 1;
    let outer = read_block(data, &mut end, "body").ok()?;
    if outer.flags != 0 || end != data.len() {
        return None;
    }
    let mut cursor = 18;
    let props = read_block(outer.payload, &mut cursor, "body properties").ok()?;
    let fields = parse_param_pairs(&cstring_text(props.payload));
    let id = param_value(&fields, "MODELID")?;
    let model = models
        .iter()
        .find(|m| pcblib_model_id(m).as_deref() == Some(id))?;
    if model.stream.is_empty() {
        return None;
    }
    let mut bytes = data[..body].to_vec();
    bytes.extend_from_slice(&outer.payload[..18]);
    for (payload, skip) in [
        (props.payload, ["MODELID", "MODEL.NAME"]),
        (model.entry.as_slice(), ["ID", "NAME"]),
    ] {
        for field in payload.split(|&b| b == b'|') {
            let key = field.split(|&b| b == b'=').next()?;
            if !skip.iter().any(|s| key.eq_ignore_ascii_case(s.as_bytes())) {
                bytes.push(b'|');
                bytes.extend_from_slice(field);
            }
        }
        bytes.push(0);
    }
    bytes.extend_from_slice(&outer.payload[cursor..]);
    Some((bytes, Some(&model.stream)))
}
