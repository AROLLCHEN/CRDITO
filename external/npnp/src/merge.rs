use std::collections::{HashMap, HashSet};
use std::fs::{self, File};
use std::io::{Cursor, Read, Seek, Write};
use std::path::{Path, PathBuf};
use std::time::{SystemTime, UNIX_EPOCH};

use cfb::CompoundFile;
use encoding_rs::{GBK, WINDOWS_1252};

use crate::error::{AppError, Result};
use crate::pcblib::{PcbLibrary, write_pcblib};
use crate::schlib::{Component, write_schlib_library};
use crate::util::{
    decode_ascii_numeric_character_references, legacy_misdecoded_gbk_text,
    repair_misdecoded_gbk_text,
};

const PCBLIB_LIBRARY_DATA_TEMPLATE: &str = include_str!("pcblib_library_data_template.txt");
mod reuse;

#[derive(Debug, Clone)]
pub(crate) struct SchlibRecord {
    pub(crate) name: String,
    pub(crate) description: String,
    pub(crate) header_part_count: usize,
    pub(crate) weight: usize,
    pub(crate) identity: Option<String>,
    pub(crate) data: Vec<u8>,
    pub(crate) pin_wide_text: Option<Vec<u8>>,
}

#[derive(Debug, Clone)]
pub(crate) struct PcblibComponentRecord {
    pub(crate) name: String,
    pub(crate) primitive_count: i32,
    pub(crate) parameters: Vec<u8>,
    pub(crate) wide_strings: Vec<u8>,
    extended: Option<(i32, Vec<u8>)>,
    pub(crate) data: Vec<u8>,
    pub(crate) unique_id_primitive_information: Vec<u8>,
}

#[derive(Debug, Clone)]
pub(crate) struct PcblibModelRecord {
    pub(crate) entry: Vec<u8>,
    pub(crate) stream: Vec<u8>,
}

#[derive(Debug, Clone, Default)]
pub(crate) struct PcblibRecordLibrary {
    pub(crate) components: Vec<PcblibComponentRecord>,
    pub(crate) models: Vec<PcblibModelRecord>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct LocalMergeSummary {
    pub resolved_footprint: Option<String>,
    pub schematic_components: usize,
    pub pcb_components: usize,
    pub models: usize,
}

/// Merges already-generated Altium libraries without contacting EasyEDA/LCSC.
/// The outputs must be separate staging files so callers can validate and
/// atomically replace their persistent unified library pair.
pub fn merge_local_libraries(
    existing_schlib: Option<&Path>,
    existing_pcblib: Option<&Path>,
    incoming_schlib: &Path,
    incoming_pcblib: &Path,
    output_schlib: &Path,
    output_pcblib: &Path,
    replace: bool,
) -> Result<LocalMergeSummary> {
    merge_selected_libraries(existing_schlib, existing_pcblib, incoming_schlib, incoming_pcblib,
        output_schlib, output_pcblib, replace, None, false)
}

#[allow(clippy::too_many_arguments)]
pub fn merge_selected_libraries(
    existing_schlib: Option<&Path>,
    existing_pcblib: Option<&Path>,
    incoming_schlib: &Path,
    incoming_pcblib: &Path,
    output_schlib: &Path,
    output_pcblib: &Path,
    replace: bool,
    selection: Option<(&str, &str)>,
    prefer_named_pattern: bool,
) -> Result<LocalMergeSummary> {
    if existing_schlib.is_some() != existing_pcblib.is_some() {
        return Err(AppError::Other(
            "existing unified libraries must be supplied as a SchLib/PcbLib pair".to_string(),
        ));
    }
    if output_schlib == incoming_schlib || output_pcblib == incoming_pcblib {
        return Err(AppError::Other(
            "local merge outputs must not overwrite incoming libraries".to_string(),
        ));
    }

    let mut incoming_schematic = read_schlib_records(incoming_schlib)?;
    let mut incoming_pcb = read_pcblib_records(incoming_pcblib)?;
    if let Some((symbol, footprint)) = selection {
        incoming_schematic.retain(|part| part.name.eq_ignore_ascii_case(symbol));
        incoming_pcb.components.retain(|part| part.name.eq_ignore_ascii_case(footprint));
        if incoming_schematic.len() != 1 || incoming_pcb.components.len() != 1 {
            return Err(AppError::Other(format!("missing or ambiguous library pair: {symbol} / {footprint}")));
        }
        let data = &incoming_pcb.components[0].data;
        let mut references = HashSet::new();
        for field in data.split(|b| *b == b'|' || *b == 0) {
            if field.len() > 8 && field[..8].eq_ignore_ascii_case(b"MODELID=") {
                references.insert(String::from_utf8_lossy(&field[8..]).to_ascii_uppercase());
            }
        }
        incoming_pcb.models.retain(|model| pcblib_model_id(model)
            .is_some_and(|id| references.remove(&id.to_ascii_uppercase())));
        if !references.is_empty() {
            return Err(AppError::Other(format!("unresolved model in {footprint}")));
        }
    }
    if incoming_schematic.is_empty() || incoming_pcb.components.is_empty() {
        return Err(AppError::Other(
            "incoming SchLib/PcbLib must both contain at least one component".to_string(),
        ));
    }

    let mut schematic = match existing_schlib {
        Some(path) => read_schlib_records(path)?,
        None => Vec::new(),
    };
    let mut pcb = match existing_pcblib {
        Some(path) => read_pcblib_records(path)?,
        None => PcblibRecordLibrary::default(),
    };

    let skipped = incoming_schematic.first().filter(|_| !replace && incoming_schematic.len() == 1)
        .and_then(|s| schematic.iter().find(|old|
            old.name.eq_ignore_ascii_case(&s.name) || same_schematic_identity(old, s)));
    let resolved = if let Some(old) = skipped {
        // Retaining the old symbol also retains its exact mapping. Don't add
        // an unreferenced pattern or STEP from the rejected symbol.
        incoming_pcb.components.clear();
        incoming_pcb.models.clear();
        pcb.components.iter().find(|p| reuse::linked(old, &p.name))
            .map(|p| (old.name.clone(), p.name.clone()))
    } else if prefer_named_pattern {
        let ([symbol], [pattern]) = (incoming_schematic.as_mut_slice(), incoming_pcb.components.as_slice()) else {
            return Err(AppError::Other("named placement requires one library pair".into()));
        };
        if !reuse::linked(symbol, &pattern.name) {
            return Err(AppError::Other("named placement footprint link mismatch".into()));
        }
        let mut matches = pcb.components.iter().filter(|p| p.name.eq_ignore_ascii_case(&pattern.name));
        let name = if let Some(existing) = matches.next() {
            if matches.next().is_some() {
                return Err(AppError::Other("ambiguous destination footprint".into()));
            }
            if existing.name != pattern.name {
                reuse::rewrite(symbol, &pattern.name, &existing.name)?;
            }
            incoming_pcb.components.clear();
            incoming_pcb.models.clear();
            existing.name.clone()
        } else {
            pattern.name.clone()
        };
        Some((symbol.name.clone(), name))
    } else {
        reuse::resolve(&pcb, &mut incoming_pcb, &mut incoming_schematic)?
    };
    for incoming in incoming_schematic {
        let existing_index = schematic.iter().position(|current| {
            same_schematic_identity(current, &incoming)
                || current.name.eq_ignore_ascii_case(&incoming.name)
        });
        match existing_index {
            Some(index) if replace => schematic[index] = incoming,
            Some(_) => {}
            None => schematic.push(incoming),
        }
    }

    for incoming in incoming_pcb.components {
        let existing_index = pcb
            .components
            .iter()
            .position(|current| current.name.eq_ignore_ascii_case(&incoming.name));
        match existing_index {
            Some(index) if replace => pcb.components[index] = incoming,
            Some(_) => {}
            None => pcb.components.push(incoming),
        }
    }

    // Parse each model's metadata once instead of once for every incoming pair.
    let mut model_index = HashMap::new();
    for (index, current) in pcb.models.iter().enumerate() {
        if let Some(id) = pcblib_model_id(current) {
            model_index.entry(id.to_ascii_uppercase()).or_insert(index);
        }
    }
    for incoming_model in incoming_pcb.models {
        let incoming_id = pcblib_model_id(&incoming_model).map(|id| id.to_ascii_uppercase());
        let existing_index = match &incoming_id {
            Some(id) => model_index.get(id).copied(),
            None => pcb.models.iter().position(|current|
                current.entry == incoming_model.entry && current.stream == incoming_model.stream),
        };
        match existing_index {
            Some(index) if pcb.models[index].stream != incoming_model.stream =>
                return Err(AppError::Other("STEP model ID collision; refusing to change an existing footprint".into())),
            Some(index) if replace => pcb.models[index] = incoming_model,
            Some(_) => {}
            None => {
                if let Some(id) = incoming_id {
                    model_index.insert(id, pcb.models.len());
                }
                pcb.models.push(incoming_model);
            }
        }
    }

    if let Some(parent) = output_schlib.parent() {
        fs::create_dir_all(parent)?;
    }
    if let Some(parent) = output_pcblib.parent() {
        fs::create_dir_all(parent)?;
    }
    write_schlib_records(&schematic, output_schlib)?;
    write_pcblib_records(&pcb, output_pcblib)?;

    let expected_symbols: Vec<_> = schematic.into_iter().map(|record| record.name).collect();
    let expected_pads: Vec<_> = pcb.components.into_iter()
        .map(|part| (part.name, part.primitive_count)).collect();
    let expected_models: Vec<_> = pcb.models.into_iter()
        .map(|model| (pcblib_model_id(&model), model.stream.len())).collect();
    let verified_schematic = read_schlib_records(output_schlib)?;
    let verified_pcb = read_pcblib_records(output_pcblib)?;
    if verified_schematic.iter().map(|record| &record.name).ne(&expected_symbols)
        || verified_pcb.components.iter().map(|part| (&part.name, part.primitive_count))
            .ne(expected_pads.iter().map(|(name, n)| (name, *n)))
        || verified_pcb.models.iter().map(|model| (pcblib_model_id(model), model.stream.len()))
            .ne(expected_models)
    {
        return Err(AppError::Other(
            "merged library symbol, footprint or model verification mismatch".to_string(),
        ));
    }

    if let Some((symbol, name)) = &resolved {
        let part = verified_schematic.iter().find(|s| s.name == *symbol);
        if !verified_pcb.components.iter().any(|p| p.name == *name)
            || !part.is_some_and(|s| reuse::linked(s, name)) {
            return Err(AppError::Other(format!("footprint link verification failed: {symbol} / {name}")));
        }
    }
    Ok(LocalMergeSummary {
        resolved_footprint: resolved.map(|(_, name)| name),
        schematic_components: verified_schematic.len(),
        pcb_components: verified_pcb.components.len(),
        models: verified_pcb.models.len(),
    })
}

fn same_schematic_identity(left: &SchlibRecord, right: &SchlibRecord) -> bool {
    match (left.identity.as_deref(), right.identity.as_deref()) {
        (Some(left), Some(right)) => left.eq_ignore_ascii_case(right),
        _ => false,
    }
}

fn pcblib_model_id(model: &PcblibModelRecord) -> Option<String> {
    let text = cstring_text(&model.entry);
    parse_param_pairs(&text)
        .into_iter()
        .find(|(name, _)| name.eq_ignore_ascii_case("ID"))
        .map(|(_, value)| value)
        .filter(|value| !value.trim().is_empty())
}

pub(crate) fn schlib_record_from_component(component: &Component) -> Result<SchlibRecord> {
    let path = temp_path("npnp_schlib_record", "SchLib");
    let result = (|| {
        write_schlib_library(std::slice::from_ref(component), &path)?;
        let mut records = read_schlib_records(&path)?;
        records.pop().ok_or_else(|| {
            AppError::Other("failed to capture temporary SchLib component".to_string())
        })
    })();
    fs::remove_file(&path).ok();
    result
}

pub(crate) fn pcblib_records_from_library(library: &PcbLibrary) -> Result<PcblibRecordLibrary> {
    let path = temp_path("npnp_pcblib_record", "PcbLib");
    let result = (|| {
        write_pcblib(library, &path)?;
        read_pcblib_records(&path)
    })();
    fs::remove_file(&path).ok();
    result
}

pub(crate) fn read_schlib_records(path: &Path) -> Result<Vec<SchlibRecord>> {
    let file = File::open(path)?;
    let mut compound = CompoundFile::open(file)?;
    let header = read_stream_bytes(&mut compound, "/FileHeader")?;
    let header_pairs = first_schlib_param_block_pairs(&header, "SchLib file header")?;
    let names = read_schlib_component_names(&header, &header_pairs)?;

    let derived_sections = collect_sections(names.iter().map(String::as_str));
    let explicit_sections = read_schlib_section_keys(&mut compound).unwrap_or_default();
    let resolved_sections = resolve_section_keys(
        &mut compound,
        &names,
        &explicit_sections,
        &derived_sections,
        "Data",
    )?;
    let mut records = Vec::with_capacity(names.len());
    for (index, name) in names.into_iter().enumerate() {
        let section_key = &resolved_sections[index];
        let data = read_stream_bytes(&mut compound, &format!("/{section_key}/Data"))?;
        let pin_wide_text =
            read_stream_bytes(&mut compound, &format!("/{section_key}/PinWideText")).ok();
        records.push(parse_schlib_record(name, data, pin_wide_text)?);
    }
    Ok(records)
}

fn read_schlib_component_names(
    header: &[u8],
    header_pairs: &[(String, String)],
) -> Result<Vec<String>> {
    if let Some(count) = parse_usize_param(header_pairs, "COMPCOUNT") {
        return Ok((0..count)
            .filter_map(|index| param_value(header_pairs, &format!("LIBREF{index}")))
            .map(ToOwned::to_owned)
            .collect());
    }

    // AD26's object writer stores the component index as a binary tail after
    // the NUL-terminated parameter block: Int32 count followed by Pascal
    // short strings. Preserve those names exactly so storage resolution can
    // use SectionKeys or the LCSC suffix fallback.
    let mut start = 0usize;
    let _ = read_block(header, &mut start, "SchLib header parameter")?;
    if start + 4 > header.len() {
        return Err(AppError::Other(
            "SchLib header has a truncated binary component index".to_string(),
        ));
    }
    let count = u32::from_le_bytes(header[start..start + 4].try_into().unwrap()) as usize;
    let mut offset = start + 4;
    let mut names = Vec::with_capacity(count);
    for _ in 0..count {
        let block = read_block(header, &mut offset, "SchLib binary component name")?;
        names.push(parse_pascal_short_string(block.payload));
    }
    Ok(names)
}

pub(crate) fn write_schlib_records(records: &[SchlibRecord], output_path: &Path) -> Result<()> {
    if records.is_empty() {
        return Err(AppError::Other(
            "cannot write empty SchLib library".to_string(),
        ));
    }

    let sections = collect_sections(records.iter().map(|record| record.name.as_str()));
    let section_pairs =
        collect_section_key_pairs(records.iter().map(|record| record.name.as_str()), &sections);
    let file = File::create(output_path)?;
    let mut compound = CompoundFile::create(file)?;

    write_stream(
        &mut compound,
        "/FileHeader",
        &schlib_file_header_bytes(records),
    )?;
    if !section_pairs.is_empty() {
        write_stream(
            &mut compound,
            "/SectionKeys",
            &schlib_section_keys_bytes(&section_pairs),
        )?;
    }
    for (record, section_key) in records.iter().zip(sections.iter()) {
        compound.create_storage(&format!("/{section_key}/"))?;
        write_stream(&mut compound, &format!("/{section_key}/Data"), &record.data)?;
        if let Some(pin_wide_text) = record.pin_wide_text.as_deref() {
            write_stream(
                &mut compound,
                &format!("/{section_key}/PinWideText"),
                pin_wide_text,
            )?;
        }
    }
    write_stream(&mut compound, "/Storage", &schlib_storage_bytes())?;
    compound.flush()?;
    Ok(())
}

// CFB reads and writes many small sectors. For ordinary-sized libraries,
// batch OS I/O without changing the compound file format or read-back checks.
const BUFFER_LIMIT: u64 = 128 * 1024 * 1024;

pub(crate) fn read_pcblib_records(path: &Path) -> Result<PcblibRecordLibrary> {
    let file = File::open(path)?;
    let size = file.metadata()?.len();
    if size <= BUFFER_LIMIT {
        let mut bytes = Vec::with_capacity(size as usize);
        file.take(size).read_to_end(&mut bytes)?;
        return read_pcb_from(Cursor::new(bytes));
    }
    read_pcb_from(file)
}

fn read_pcb_from(file: impl Read + Seek) -> Result<PcblibRecordLibrary> {
    let mut compound = CompoundFile::open(file)?;
    let names = read_pcblib_component_names(&mut compound)?;
    let derived_sections = collect_sections(names.iter().map(String::as_str));
    let explicit_sections = read_pcblib_section_keys(&mut compound).unwrap_or_default();
    let resolved_sections = resolve_section_keys(
        &mut compound,
        &names,
        &explicit_sections,
        &derived_sections,
        "Header",
    )?;

    let mut components = Vec::with_capacity(names.len());
    for (index, name) in names.into_iter().enumerate() {
        let section_key = &resolved_sections[index];
        let primitive_count = read_storage_header(
            &mut compound,
            &format!("/{section_key}/Header"),
            "PcbLib component header",
        )?;
        let parameters = read_stream_bytes(&mut compound, &format!("/{section_key}/Parameters"))?;
        let wide_strings =
            read_stream_bytes(&mut compound, &format!("/{section_key}/WideStrings"))?;
        let data = read_stream_bytes(&mut compound, &format!("/{section_key}/Data"))?;
        let extra = format!("/{section_key}/ExtendedPrimitiveInformation");
        let extended = if compound.exists(&format!("{extra}/Data")) {
            Some((read_storage_header(&mut compound, &format!("{extra}/Header"), "extended primitives")?,
                read_stream_bytes(&mut compound, &format!("{extra}/Data"))?))
        } else { None };
        let unique_id_primitive_information =
            read_unique_id_primitive_information(&mut compound, section_key);
        let parameter_pairs = first_param_block_pairs(&parameters, "PcbLib parameters")?;
        let logical_name = param_value(&parameter_pairs, "PATTERN")
            .map(decode_ascii_numeric_character_references)
            .unwrap_or_else(|| decode_ascii_numeric_character_references(&name));
        components.push(PcblibComponentRecord {
            name: logical_name,
            primitive_count,
            parameters,
            wide_strings,
            extended,
            data,
            unique_id_primitive_information,
        });
    }

    let model_count = read_storage_header(
        &mut compound,
        "/Library/Models/Header",
        "PcbLib models header",
    )?;
    let model_entries = read_pcblib_model_entries(&mut compound, model_count.max(0) as usize)?;

    Ok(PcblibRecordLibrary {
        components,
        models: model_entries,
    })
}

pub(crate) fn write_pcblib_records(
    library: &PcblibRecordLibrary,
    output_path: &Path,
) -> Result<()> {
    let size = library.models.iter().map(|m| m.stream.len() as u64).sum::<u64>()
        + library.components.iter().map(|c| c.data.len() as u64).sum::<u64>();
    if size <= BUFFER_LIMIT {
        let mut buffer = Cursor::new(Vec::with_capacity((size + size / 16 + 65536) as usize));
        write_pcb_to(library, output_path, &mut buffer)?;
        fs::write(output_path, buffer.into_inner())?;
        return Ok(());
    }
    write_pcb_to(library, output_path, File::create(output_path)?)
}

fn write_pcb_to(library: &PcblibRecordLibrary, output_path: &Path, file: impl Read + Write + Seek) -> Result<()> {
    let mut compound = CompoundFile::create(file)?;
    // Keep PATTERN and SchLib links intact. AD sanitizes these characters
    // when looking up the compound-file storage, not the logical name.
    let mut used = HashSet::new();
    let sections: Vec<_> = library.components.iter()
        .map(|record| unique_section_key(&pcb_storage_alias(&record.name), &mut used))
        .collect();
    let section_pairs = collect_section_key_pairs(
        library.components.iter().map(|record| record.name.as_str()),
        &sections,
    );

    write_stream(&mut compound, "/FileHeader", &pcblib_file_header_bytes())?;
    if !section_pairs.is_empty() {
        write_stream(
            &mut compound,
            "/SectionKeys",
            &pcblib_section_keys_bytes(&section_pairs),
        )?;
    }

    compound.create_storage("/Library/")?;
    write_stream(&mut compound, "/Library/Header", &storage_header_bytes(1))?;
    write_stream(
        &mut compound,
        "/Library/Data",
        &pcblib_library_data_bytes(library, output_path),
    )?;

    compound.create_storage("/Library/Models/")?;
    write_stream(
        &mut compound,
        "/Library/Models/Header",
        &storage_header_bytes(library.models.len() as i32),
    )?;
    write_stream(
        &mut compound,
        "/Library/Models/Data",
        &pcblib_models_data_bytes(&library.models),
    )?;
    for (index, model) in library.models.iter().enumerate() {
        write_stream(
            &mut compound,
            &format!("/Library/Models/{index}"),
            &model.stream,
        )?;
    }

    compound.create_storage("/Library/Textures/")?;
    write_stream(
        &mut compound,
        "/Library/Textures/Header",
        &storage_header_bytes(0),
    )?;
    write_stream(&mut compound, "/Library/Textures/Data", &[])?;

    compound.create_storage("/Library/ModelsNoEmbed/")?;
    write_stream(
        &mut compound,
        "/Library/ModelsNoEmbed/Header",
        &storage_header_bytes(0),
    )?;
    write_stream(&mut compound, "/Library/ModelsNoEmbed/Data", &[])?;

    for (component, section_key) in library.components.iter().zip(sections.iter()) {
        compound.create_storage(&format!("/{section_key}/"))?;
        write_stream(
            &mut compound,
            &format!("/{section_key}/Header"),
            &storage_header_bytes(component.primitive_count),
        )?;
        write_stream(
            &mut compound,
            &format!("/{section_key}/Parameters"),
            &normalize_pcblib_parameters(&component.parameters, &component.name)?,
        )?;
        write_stream(
            &mut compound,
            &format!("/{section_key}/WideStrings"),
            &component.wide_strings,
        )?;
        write_stream(
            &mut compound,
            &format!("/{section_key}/Data"),
            &normalize_pcblib_component_data(&component.data, &component.name)?,
        )?;
        if let Some((count, data)) = &component.extended {
            let extra = format!("/{section_key}/ExtendedPrimitiveInformation");
            compound.create_storage(&extra)?;
            write_stream(&mut compound, &format!("{extra}/Header"), &storage_header_bytes(*count))?;
            write_stream(&mut compound, &format!("{extra}/Data"), data)?;
        }
        compound.create_storage(&format!("/{section_key}/UniqueIdPrimitiveInformation/"))?;
        let mut offset = 0;
        let mut id_count = 0;
        while offset < component.unique_id_primitive_information.len() {
            read_block(&component.unique_id_primitive_information, &mut offset, "primitive ID")?;
            id_count += 1;
        }
        write_stream(
            &mut compound,
            &format!("/{section_key}/UniqueIdPrimitiveInformation/Header"),
            &storage_header_bytes(id_count),
        )?;
        write_stream(
            &mut compound,
            &format!("/{section_key}/UniqueIdPrimitiveInformation/Data"),
            &component.unique_id_primitive_information,
        )?;
    }

    compound.flush()?;
    Ok(())
}

pub(crate) fn normalize_lcsc_id(value: &str) -> Option<String> {
    let trimmed = value.trim();
    let Some(digits) = trimmed
        .strip_prefix('C')
        .or_else(|| trimmed.strip_prefix('c'))
    else {
        return None;
    };
    if digits.is_empty() || !digits.bytes().all(|byte| byte.is_ascii_digit()) {
        return None;
    }
    Some(format!("C{digits}"))
}

fn parse_schlib_record(
    name: String,
    data: Vec<u8>,
    pin_wide_text: Option<Vec<u8>>,
) -> Result<SchlibRecord> {
    let blocks = parse_block_stream(&data, "SchLib component data")?;
    let mut description = String::new();
    let mut header_part_count = 2usize;
    let mut identity = None;

    for block in &blocks {
        if block.flags != 0 {
            continue;
        }
        let pairs = parse_param_pairs(&schlib_cstring_text(block.payload));
        if param_value(&pairs, "RECORD").is_some_and(|value| value == "1") {
            if let Some(value) = param_value(&pairs, "COMPONENTDESCRIPTION") {
                description = value.to_string();
            }
            if let Some(value) =
                param_value(&pairs, "PARTCOUNT").and_then(|value| value.parse().ok())
            {
                header_part_count = value;
            }
        }
        if identity.is_none() {
            identity = extract_schlib_identity(&pairs);
        }
    }

    Ok(SchlibRecord {
        name,
        description,
        header_part_count,
        weight: blocks.len(),
        identity,
        data,
        pin_wide_text,
    })
}

fn read_schlib_section_keys(compound: &mut CompoundFile<File>) -> Result<HashMap<String, String>> {
    let data = match read_stream_bytes(compound, "/SectionKeys") {
        Ok(data) => data,
        Err(_) => return Ok(HashMap::new()),
    };
    let pairs = first_schlib_param_block_pairs(&data, "SchLib section keys")?;
    let count = parse_usize_param(&pairs, "KeyCount").unwrap_or(0);
    let mut sections = HashMap::with_capacity(count);
    for index in 0..count {
        let Some(name) = param_value(&pairs, &format!("LibRef{index}")) else {
            continue;
        };
        let Some(section_key) = param_value(&pairs, &format!("SectionKey{index}")) else {
            continue;
        };
        if !name.trim().is_empty() && !section_key.trim().is_empty() {
            sections.insert(name.to_string(), section_key.to_string());
        }
    }
    Ok(sections)
}

fn extract_schlib_identity(pairs: &[(String, String)]) -> Option<String> {
    let name = param_value(pairs, "NAME")?;
    let value = param_value(pairs, "TEXT")?;
    if !matches_param_name(name) {
        return None;
    }
    normalize_lcsc_id(value)
}

fn matches_param_name(name: &str) -> bool {
    matches!(
        name.trim().to_ascii_lowercase().as_str(),
        "npnp_component_id" | "supplier part" | "supplier part number" | "lcsc id"
    )
}

fn read_pcblib_component_names(compound: &mut CompoundFile<impl Read + Seek>) -> Result<Vec<String>> {
    let data = read_stream_bytes(compound, "/Library/Data")?;
    let mut offset = 0usize;
    let _ = read_block(&data, &mut offset, "PcbLib library data params")?;
    if offset + 4 > data.len() {
        return Err(AppError::InvalidResponse(
            "invalid PcbLib library data stream".to_string(),
        ));
    }
    let count = u32::from_le_bytes(data[offset..offset + 4].try_into().unwrap()) as usize;
    offset += 4;
    let mut names = Vec::with_capacity(count);
    for _ in 0..count {
        let block = read_block(&data, &mut offset, "PcbLib component name")?;
        names.push(parse_pascal_short_string(block.payload));
    }
    Ok(names)
}

fn read_pcblib_section_keys(compound: &mut CompoundFile<impl Read + Seek>) -> Result<HashMap<String, String>> {
    let data = match read_stream_bytes(compound, "/SectionKeys") {
        Ok(data) => data,
        Err(_) => return Ok(HashMap::new()),
    };
    let mut offset = 0usize;
    if offset + 4 > data.len() {
        return Err(AppError::InvalidResponse(
            "invalid PcbLib section keys stream".to_string(),
        ));
    }
    let count = i32::from_le_bytes(data[offset..offset + 4].try_into().unwrap()).max(0) as usize;
    offset += 4;
    let mut sections = HashMap::with_capacity(count);
    for _ in 0..count {
        let name_block = read_block(&data, &mut offset, "PcbLib section key name")?;
        let key_block = read_block(&data, &mut offset, "PcbLib section key value")?;
        let name = parse_pascal_short_string(name_block.payload);
        let section_key = parse_pascal_short_string(key_block.payload);
        if !name.trim().is_empty() && !section_key.trim().is_empty() {
            sections.insert(name, section_key);
        }
    }
    Ok(sections)
}

fn read_pcblib_model_entries(
    compound: &mut CompoundFile<impl Read + Seek>,
    count: usize,
) -> Result<Vec<PcblibModelRecord>> {
    let data = read_stream_bytes(compound, "/Library/Models/Data")?;
    let mut offset = 0usize;
    let mut records = Vec::with_capacity(count);
    for index in 0..count {
        if offset + 4 > data.len() {
            return Err(AppError::InvalidResponse(
                "invalid PcbLib models data stream".to_string(),
            ));
        }
        let len = i32::from_le_bytes(data[offset..offset + 4].try_into().unwrap());
        if len < 0 {
            return Err(AppError::InvalidResponse(
                "invalid negative PcbLib model record length".to_string(),
            ));
        }
        let len = len as usize;
        offset += 4;
        if offset + len > data.len() {
            return Err(AppError::InvalidResponse(
                "truncated PcbLib model record".to_string(),
            ));
        }
        let entry = data[offset..offset + len].to_vec();
        offset += len;
        let stream = read_stream_bytes(compound, &format!("/Library/Models/{index}"))?;
        records.push(PcblibModelRecord { entry, stream });
    }
    Ok(records)
}

fn read_storage_header(compound: &mut CompoundFile<impl Read + Seek>, path: &str, label: &str) -> Result<i32> {
    let data = read_stream_bytes(compound, path)?;
    if data.len() < 4 {
        return Err(AppError::InvalidResponse(format!("invalid {label} stream")));
    }
    Ok(i32::from_le_bytes(data[..4].try_into().unwrap()))
}

fn read_stream_bytes(compound: &mut CompoundFile<impl Read + Seek>, path: &str) -> Result<Vec<u8>> {
    let mut stream = compound.open_stream(path)?;
    let mut data = Vec::new();
    stream.read_to_end(&mut data)?;
    Ok(data)
}

fn read_unique_id_primitive_information(
    compound: &mut CompoundFile<impl Read + Seek>,
    section_key: &str,
) -> Vec<u8> {
    for storage_name in [
        "UniqueIDPrimitiveInformation",
        "UniqueIdPrimitiveInformation",
    ] {
        let path = format!("/{section_key}/{storage_name}/Data");
        if let Ok(data) = read_stream_bytes(compound, &path) {
            return data;
        }
    }

    // Libraries emitted by the standard object writer may omit this optional
    // mapping. The component primitive stream remains authoritative; npnp
    // will recreate an empty mapping storage in the merged library.
    Vec::new()
}

fn pcb_storage_alias(name: &str) -> String {
    name.replace(['*', '?', '"', '<', '>', '|'], "_")
}

fn resolve_section_keys(
    compound: &mut CompoundFile<impl Read + Seek>,
    names: &[String],
    explicit_sections: &HashMap<String, String>,
    derived_sections: &[String],
    required_stream: &str,
) -> Result<Vec<String>> {
    let root_storages: Vec<String> = compound
        .read_root_storage()
        .filter(|entry| entry.is_storage())
        .map(|entry| entry.name().to_string())
        .collect();
    let available: Vec<String> = root_storages
        .into_iter()
        .filter(|section_key| {
            compound
                .open_stream(&format!("/{section_key}/{required_stream}"))
                .is_ok()
        })
        .collect();

    let mut resolved = vec![None; names.len()];
    let mut used = HashSet::new();

    // Resolve all unambiguous names first. This matters when two logical names
    // share an LCSC suffix and only one of their storage names is damaged.
    for (index, name) in names.iter().enumerate() {
        let explicit = explicit_sections.get(name).map(String::as_str);
        let mut candidates = section_key_candidates(name, explicit, &derived_sections[index]);
        let repaired_name = repair_misdecoded_gbk_text(name);
        if repaired_name != *name {
            for candidate in section_key_candidates(
                &repaired_name,
                None,
                &section_key_from_name(&repaired_name),
            ) {
                push_unique_section_key(&mut candidates, candidate);
            }
        }
        let legacy_name = legacy_misdecoded_gbk_text(name);
        if legacy_name != *name {
            for candidate in section_key_candidates(
                &legacy_name,
                None,
                &section_key_from_name(&legacy_name),
            ) {
                push_unique_section_key(&mut candidates, candidate);
            }
        }
        if let Some(actual) = candidates.iter().find_map(|candidate| {
            available
                .iter()
                .find(|section| !used.contains(*section) && section.eq_ignore_ascii_case(candidate))
                .cloned()
        }) {
            used.insert(actual.clone());
            resolved[index] = Some(actual);
        }
    }

    // Some Altium writers replace Windows filename punctuation in OLE keys
    // without a SectionKeys entry. Reserve exact matches before trying aliases.
    let mut aliases = HashMap::new();
    for (index, name) in names.iter().enumerate() {
        if resolved[index].is_none() && name.contains(['*', '?', '"', '<', '>', '|']) {
            let key = section_key_from_name(&pcb_storage_alias(name));
            aliases.entry(key.to_ascii_lowercase())
                .and_modify(|candidate| *candidate = None)
                .or_insert(Some(index));
        }
    }
    for section in &available {
        if !used.contains(section)
            && let Some(Some(index)) = aliases.get(&section.to_ascii_lowercase())
        {
            resolved[*index] = Some(section.clone());
            used.insert(section.clone());
        }
    }

    // Some third-party writers encode a non-ASCII logical name differently in
    // Library/Data and in the OLE storage name, then omit SectionKeys. Match
    // only when the LCSC suffix identifies exactly one remaining storage.
    for (index, name) in names.iter().enumerate() {
        if resolved[index].is_some() {
            continue;
        }
        let Some(identity) = component_name_lcsc_suffix(name) else {
            continue;
        };
        let matching: Vec<&String> = available
            .iter()
            .filter(|section| {
                !used.contains(*section)
                    && component_name_lcsc_suffix(section)
                        .is_some_and(|candidate| candidate.eq_ignore_ascii_case(identity))
            })
            .collect();
        if matching.len() == 1 {
            let actual = matching[0].clone();
            used.insert(actual.clone());
            resolved[index] = Some(actual);
        }
    }

    let unresolved: Vec<&str> = names
        .iter()
        .zip(resolved.iter())
        .filter_map(|(name, section)| section.is_none().then_some(name.as_str()))
        .collect();
    if !unresolved.is_empty() {
        return Err(AppError::Other(format!(
            "components [{}] have no unambiguous {required_stream} storage; available [{}]",
            unresolved.join(", "),
            available.join(", ")
        )));
    }

    Ok(resolved.into_iter().map(Option::unwrap).collect())
}

fn component_name_lcsc_suffix(name: &str) -> Option<&str> {
    let bytes = name.as_bytes();
    for index in (0..bytes.len().saturating_sub(2)).rev() {
        if bytes[index] != b'_' || !matches!(bytes[index + 1], b'C' | b'c') {
            continue;
        }
        let digits = &bytes[index + 2..];
        if !digits.is_empty() && digits.iter().all(u8::is_ascii_digit) {
            return Some(&name[index + 1..]);
        }
    }
    None
}

fn first_param_block_pairs(data: &[u8], label: &str) -> Result<Vec<(String, String)>> {
    let mut offset = 0usize;
    let block = read_block(data, &mut offset, label)?;
    if block.flags != 0 {
        return Err(AppError::InvalidResponse(format!(
            "missing text block in {label}"
        )));
    }
    Ok(parse_param_pairs(&cstring_text(block.payload)))
}

fn normalize_pcblib_parameters(data: &[u8], logical_name: &str) -> Result<Vec<u8>> {
    let pairs = first_param_block_pairs(data, "PcbLib parameters")?;
    let mut params = SchParams::default();
    params.push("PATTERN", logical_name);
    for (key, value) in pairs {
        if !key.eq_ignore_ascii_case("PATTERN") {
            params.push(key, value);
        }
    }
    let mut writer = PcbWriter::default();
    writer.write_cstring_param_block(&params);
    Ok(writer.into_inner())
}

fn normalize_pcblib_component_data(data: &[u8], logical_name: &str) -> Result<Vec<u8>> {
    let mut offset = 0usize;
    let first = read_block(data, &mut offset, "PcbLib component name")?;
    if first.flags != 0 {
        return Err(AppError::InvalidResponse(
            "PcbLib component data has no leading name block".to_string(),
        ));
    }
    let mut writer = PcbWriter::default();
    writer.write_string_block(logical_name);
    writer.write_bytes(&data[offset..]);
    Ok(writer.into_inner())
}

fn first_schlib_param_block_pairs(data: &[u8], label: &str) -> Result<Vec<(String, String)>> {
    let mut offset = 0usize;
    let block = read_block(data, &mut offset, label)?;
    if block.flags != 0 {
        return Err(AppError::InvalidResponse(format!(
            "missing text block in {label}"
        )));
    }
    Ok(parse_param_pairs(&schlib_cstring_text(block.payload)))
}

fn parse_usize_param(pairs: &[(String, String)], key: &str) -> Option<usize> {
    param_value(pairs, key)?.trim().parse().ok()
}

fn param_value<'a>(pairs: &'a [(String, String)], key: &str) -> Option<&'a str> {
    pairs
        .iter()
        .rev()
        .find(|(name, _)| name.eq_ignore_ascii_case(key))
        .map(|(_, value)| value.as_str())
}

fn parse_param_pairs(text: &str) -> Vec<(String, String)> {
    let mut pairs = Vec::new();
    for segment in text.split('|').filter(|segment| !segment.is_empty()) {
        let Some((name, value)) = segment.split_once('=') else {
            continue;
        };
        if let Some(key) = name.strip_prefix("%UTF8%") {
            pairs.push((key.to_string(), decode_utf8_parameter_value(value)));
        } else {
            pairs.push((name.to_string(), value.to_string()));
        }
    }
    pairs
}

fn cstring_text(data: &[u8]) -> String {
    let len = data
        .iter()
        .position(|byte| *byte == 0)
        .unwrap_or(data.len());
    let (text, _, _) = WINDOWS_1252.decode(&data[..len]);
    text.into_owned()
}

fn schlib_cstring_text(data: &[u8]) -> String {
    let len = data
        .iter()
        .position(|byte| *byte == 0)
        .unwrap_or(data.len());
    let (text, _, _) = WINDOWS_1252.decode(&data[..len]);
    text.into_owned()
}

fn decode_utf8_parameter_value(text: &str) -> String {
    let (bytes, _, _) = WINDOWS_1252.encode(text);
    String::from_utf8_lossy(&bytes).into_owned()
}

#[derive(Debug, Clone, Copy)]
struct Block<'a> {
    flags: u8,
    payload: &'a [u8],
}

fn parse_block_stream<'a>(data: &'a [u8], label: &str) -> Result<Vec<Block<'a>>> {
    let mut offset = 0usize;
    let mut blocks = Vec::new();
    while offset < data.len() {
        blocks.push(read_block(data, &mut offset, label)?);
    }
    Ok(blocks)
}

fn read_block<'a>(data: &'a [u8], offset: &mut usize, label: &str) -> Result<Block<'a>> {
    if *offset + 4 > data.len() {
        return Err(AppError::InvalidResponse(format!(
            "truncated {label} block header"
        )));
    }
    let header = u32::from_le_bytes(data[*offset..*offset + 4].try_into().unwrap());
    *offset += 4;
    let flags = (header >> 24) as u8;
    let len = (header & 0x00FF_FFFF) as usize;
    if *offset + len > data.len() {
        return Err(AppError::InvalidResponse(format!(
            "truncated {label} block payload"
        )));
    }
    let payload = &data[*offset..*offset + len];
    *offset += len;
    Ok(Block { flags, payload })
}

fn parse_pascal_short_string(data: &[u8]) -> String {
    if data.is_empty() {
        return String::new();
    }
    let len = data[0] as usize;
    let end = (1 + len).min(data.len());
    decode_single_byte_text(&data[1..end])
}

fn decode_single_byte_text(data: &[u8]) -> String {
    let raw: String = data.iter().map(|byte| char::from(*byte)).collect();
    repair_misdecoded_gbk_text(&raw)
}

fn temp_path(prefix: &str, extension: &str) -> PathBuf {
    let timestamp = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_nanos();
    std::env::temp_dir().join(format!("{prefix}_{timestamp}.{extension}"))
}

fn collect_sections<'a>(names: impl Iterator<Item = &'a str>) -> Vec<String> {
    let mut used = HashSet::new();
    names
        .map(|name| unique_section_key(name, &mut used))
        .collect()
}

fn collect_section_key_pairs<'a>(
    names: impl Iterator<Item = &'a str>,
    sections: &[String],
) -> Vec<(String, String)> {
    names
        .zip(sections.iter())
        .filter_map(|(name, section_key)| {
            (section_key.as_str() != name).then(|| (name.to_string(), section_key.clone()))
        })
        .collect()
}

fn unique_section_key(name: &str, used: &mut HashSet<String>) -> String {
    let base = section_key_from_name(name);
    if used.insert(base.clone()) {
        return base;
    }

    let mut index = 2usize;
    loop {
        let suffix = format!("_{index}");
        let max_len = 31usize.saturating_sub(suffix.encode_utf16().count());
        let prefix = truncate_utf16(&base, max_len.max(1));
        let candidate = format!("{prefix}{suffix}");
        if used.insert(candidate.clone()) {
            return candidate;
        }
        index += 1;
    }
}

fn section_key_from_name(name: &str) -> String {
    let mut key = String::new();
    for character in name.trim().chars() {
        let normalized = if matches!(character, '/' | '\\' | ':' | '!') || character.is_control() {
            '_'
        } else {
            character
        };
        if key.encode_utf16().count() + normalized.len_utf16() > 31 {
            break;
        }
        key.push(normalized);
    }
    if key.is_empty() { "_".to_string() } else { key }
}

fn truncate_utf16(value: &str, max_units: usize) -> String {
    let mut units = 0usize;
    value
        .chars()
        .take_while(|character| {
            let next = units + character.len_utf16();
            if next > max_units {
                return false;
            }
            units = next;
            true
        })
        .collect()
}

fn legacy_section_key_from_name(name: &str) -> String {
    if name.is_empty() {
        return "_".to_string();
    }
    name.chars()
        .take(31)
        .map(|character| if character == '/' { '_' } else { character })
        .collect()
}

fn section_key_candidates(name: &str, explicit: Option<&str>, derived: &str) -> Vec<String> {
    let mut candidates = Vec::new();
    if let Some(explicit) = explicit.filter(|value| !value.trim().is_empty()) {
        push_unique_section_key(&mut candidates, explicit.to_string());
    }
    push_unique_section_key(&mut candidates, derived.to_string());
    push_unique_section_key(&mut candidates, legacy_section_key_from_name(name));
    push_unique_section_key(&mut candidates, name.to_string());
    candidates
}

fn push_unique_section_key(candidates: &mut Vec<String>, value: String) {
    if value.is_empty() || candidates.iter().any(|existing| existing == &value) {
        return;
    }
    candidates.push(value);
}

fn write_stream(compound: &mut CompoundFile<impl Read + Write + Seek>, path: &str, data: &[u8]) -> std::io::Result<()> {
    let mut stream = compound.create_stream(path)?;
    stream.write_all(data)
}

fn schlib_file_header_bytes(records: &[SchlibRecord]) -> Vec<u8> {
    let mut writer = SchWriter::default();
    let mut params = SchParams::default();
    params.push(
        "HEADER",
        "Protel for Windows - Schematic Library Editor Binary File Version 5.0",
    );
    params.push(
        "WEIGHT",
        records
            .iter()
            .map(|record| record.weight)
            .sum::<usize>()
            .to_string(),
    );
    params.push("MINORVERSION", "2");
    params.push("FONTIDCOUNT", "1");
    params.push("SIZE1", "10");
    params.push("FONTNAME1", "Times New Roman");
    params.push("USEMBCS", "T");
    params.push("ISBOC", "T");
    params.push("SHEETSTYLE", "9");
    params.push("SYSTEMFONT", "1");
    params.push("BORDERON", "T");
    params.push("SHEETNUMBERSPACESIZE", "12");
    params.push("AREACOLOR", "16317695");
    params.push("SNAPGRIDON", "T");
    params.push("SNAPGRIDSIZE", "10");
    params.push("VISIBLEGRIDON", "T");
    params.push("VISIBLEGRIDSIZE", "10");
    params.push("CUSTOMX", "18000");
    params.push("CUSTOMY", "18000");
    params.push("USECUSTOMSHEET", "T");
    params.push("REFERENCEZONESON", "T");
    params.push("DISPLAY_UNIT", "0");
    params.push("COMPCOUNT", records.len().to_string());
    for (index, record) in records.iter().enumerate() {
        params.push(format!("LIBREF{index}"), &record.name);
        params.push(format!("COMPDESCR{index}"), &record.description);
        params.push(
            format!("PARTCOUNT{index}"),
            record.header_part_count.to_string(),
        );
    }
    writer.write_cstring_param_block(&params);
    writer.write_i32(records.len() as i32);
    for record in records {
        writer.write_string_block(&record.name);
    }
    writer.into_inner()
}

fn schlib_section_keys_bytes(pairs: &[(String, String)]) -> Vec<u8> {
    let mut writer = SchWriter::default();
    let mut params = SchParams::default();
    params.push("KeyCount", pairs.len().to_string());
    for (index, (name, key)) in pairs.iter().enumerate() {
        params.push(format!("LibRef{index}"), name);
        params.push(format!("SectionKey{index}"), key);
    }
    writer.write_cstring_param_block(&params);
    writer.into_inner()
}

fn schlib_storage_bytes() -> Vec<u8> {
    let mut writer = SchWriter::default();
    let mut params = SchParams::default();
    params.push("HEADER", "Icon storage");
    writer.write_cstring_param_block(&params);
    writer.into_inner()
}

fn pcblib_file_header_bytes() -> Vec<u8> {
    let mut writer = PcbWriter::default();
    let version = "PCB 6.0 Binary Library File";
    writer.write_i32(version.len() as i32);
    writer.write_pascal_short_string(version);
    writer.into_inner()
}

fn pcblib_section_keys_bytes(pairs: &[(String, String)]) -> Vec<u8> {
    let mut writer = PcbWriter::default();
    writer.write_i32(pairs.len() as i32);
    for (name, key) in pairs {
        writer.write_pascal_string(name);
        writer.write_string_block(key);
    }
    writer.into_inner()
}

fn storage_header_bytes(record_count: i32) -> Vec<u8> {
    record_count.to_le_bytes().to_vec()
}

fn pcblib_library_data_bytes(library: &PcblibRecordLibrary, output_path: &Path) -> Vec<u8> {
    let mut writer = PcbWriter::default();
    writer.write_block(0, |inner| {
        inner.write_cstring(&pcblib_library_data_params(output_path))
    });
    writer.write_u32(library.components.len() as u32);
    for component in &library.components {
        writer.write_string_block(&component.name);
    }
    writer.into_inner()
}

fn pcblib_library_data_params(output_path: &Path) -> String {
    let mut filename = output_path
        .canonicalize()
        .unwrap_or_else(|_| output_path.to_path_buf())
        .to_string_lossy()
        .replace('/', "\\");
    if let Some(stripped) = filename.strip_prefix("\\\\?\\") {
        filename = stripped.to_string();
    }
    let (date_text, time_text) = current_library_date_time();
    PCBLIB_LIBRARY_DATA_TEMPLATE
        .replace("__FILE__", &filename)
        .replace("__DATE__", &date_text)
        .replace("__TIME__", &time_text)
}

fn current_library_date_time() -> (String, String) {
    let now = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default();
    let seconds = now.as_secs() as i64;
    let days = seconds.div_euclid(86_400);
    let seconds_of_day = seconds.rem_euclid(86_400);
    let (year, month, day) = civil_from_days(days);
    let hour24 = seconds_of_day / 3_600;
    let minute = (seconds_of_day % 3_600) / 60;
    let second = seconds_of_day % 60;
    let (hour12, suffix) = match hour24 {
        0 => (12, "AM"),
        1..=11 => (hour24, "AM"),
        12 => (12, "PM"),
        _ => (hour24 - 12, "PM"),
    };
    (
        format!("{month}/{day}/{year}"),
        format!("{hour12}:{minute:02}:{second:02} {suffix}"),
    )
}

fn civil_from_days(days_since_unix_epoch: i64) -> (i64, i64, i64) {
    let z = days_since_unix_epoch + 719_468;
    let era = if z >= 0 { z } else { z - 146_096 } / 146_097;
    let day_of_era = z - era * 146_097;
    let year_of_era =
        (day_of_era - day_of_era / 1_460 + day_of_era / 36_524 - day_of_era / 146_096) / 365;
    let mut year = year_of_era + era * 400;
    let day_of_year = day_of_era - (365 * year_of_era + year_of_era / 4 - year_of_era / 100);
    let month_prime = (5 * day_of_year + 2) / 153;
    let day = day_of_year - (153 * month_prime + 2) / 5 + 1;
    let month = month_prime + if month_prime < 10 { 3 } else { -9 };
    if month <= 2 {
        year += 1;
    }
    (year, month, day)
}

fn pcblib_models_data_bytes(models: &[PcblibModelRecord]) -> Vec<u8> {
    let mut writer = PcbWriter::default();
    for model in models {
        writer.write_i32(model.entry.len() as i32);
        writer.write_bytes(&model.entry);
    }
    writer.into_inner()
}

#[derive(Debug, Default)]
struct SchParams(Vec<(String, String)>);

impl SchParams {
    fn push(&mut self, key: impl Into<String>, value: impl Into<String>) {
        self.0.push((key.into(), value.into()));
    }

    fn as_string(&self) -> String {
        let mut text = String::new();
        for (key, value) in &self.0 {
            text.push('|');
            if requires_utf8_parameter(value) {
                text.push_str("%UTF8%");
                text.push_str(key);
                text.push('=');
                text.push_str(&encode_utf8_parameter_value(value));
            } else {
                text.push_str(key);
                text.push('=');
                text.push_str(value);
            }
        }
        text
    }
}

#[derive(Debug, Default)]
struct SchWriter {
    data: Vec<u8>,
}

impl SchWriter {
    fn into_inner(self) -> Vec<u8> {
        self.data
    }

    fn write_u8(&mut self, value: u8) {
        self.data.push(value);
    }

    fn write_i32(&mut self, value: i32) {
        self.data.extend_from_slice(&value.to_le_bytes());
    }

    fn write_u32(&mut self, value: u32) {
        self.data.extend_from_slice(&value.to_le_bytes());
    }

    fn write_pascal_short_string(&mut self, value: &str) {
        let bytes = encode_legacy_short_string(value);
        let len = bytes.len().min(255);
        self.write_u8(len as u8);
        self.data.extend_from_slice(&bytes[..len]);
    }

    fn write_cstring(&mut self, value: &str) {
        self.data.extend_from_slice(&sch_encode_ansi_lossy(value));
        self.write_u8(0);
    }

    fn write_block(&mut self, flags: u8, serializer: impl FnOnce(&mut Self)) {
        let mut child = Self::default();
        serializer(&mut child);
        let child_data = child.into_inner();
        self.write_u32(((flags as u32) << 24) | child_data.len() as u32);
        self.data.extend_from_slice(&child_data);
    }

    fn write_string_block(&mut self, value: &str) {
        self.write_block(0, |writer| writer.write_pascal_short_string(value));
    }

    fn write_cstring_param_block(&mut self, params: &SchParams) {
        let text = params.as_string();
        self.write_block(0, |writer| writer.write_cstring(&text));
    }
}

fn sch_encode_ansi_lossy(text: &str) -> Vec<u8> {
    let sanitized = text.replace('\0', "?");
    let (bytes, _, _) = WINDOWS_1252.encode(&sanitized);
    bytes.into_owned()
}

#[derive(Debug, Default)]
struct PcbWriter {
    data: Vec<u8>,
}

impl PcbWriter {
    fn into_inner(self) -> Vec<u8> {
        self.data
    }

    fn write_u8(&mut self, value: u8) {
        self.data.push(value);
    }

    fn write_i32(&mut self, value: i32) {
        self.data.extend_from_slice(&value.to_le_bytes());
    }

    fn write_u32(&mut self, value: u32) {
        self.data.extend_from_slice(&value.to_le_bytes());
    }

    fn write_bytes(&mut self, value: &[u8]) {
        self.data.extend_from_slice(value);
    }

    fn write_block(&mut self, flags: u8, serializer: impl FnOnce(&mut Self)) {
        let mut child = Self::default();
        serializer(&mut child);
        let child_data = child.into_inner();
        self.write_u32(((flags as u32) << 24) | child_data.len() as u32);
        self.write_bytes(&child_data);
    }

    fn write_pascal_short_string(&mut self, value: &str) {
        let bytes = encode_legacy_short_string(value);
        let len = bytes.len().min(255);
        self.write_u8(len as u8);
        self.write_bytes(&bytes[..len]);
    }

    fn write_cstring(&mut self, value: &str) {
        self.write_bytes(&pcb_encode_ansi_lossy(value));
        self.write_u8(0);
    }

    fn write_string_block(&mut self, value: &str) {
        self.write_block(0, |writer| writer.write_pascal_short_string(value));
    }

    fn write_pascal_string(&mut self, value: &str) {
        self.write_block(0, |writer| {
            writer.write_pascal_short_string(value);
            writer.write_u8(0);
        });
    }

    fn write_cstring_param_block(&mut self, params: &SchParams) {
        let text = params.as_string();
        self.write_block(0, |writer| writer.write_cstring(&text));
    }
}

fn pcb_encode_ansi_lossy(text: &str) -> Vec<u8> {
    let sanitized = text.replace('\0', "?");
    let (bytes, _, _) = WINDOWS_1252.encode(&sanitized);
    bytes.into_owned()
}

fn encode_legacy_short_string(text: &str) -> Vec<u8> {
    let sanitized = text.replace('\0', "?");
    let (windows_bytes, _, windows_had_errors) = WINDOWS_1252.encode(&sanitized);
    if !windows_had_errors {
        return windows_bytes.into_owned();
    }
    let (gbk_bytes, _, gbk_had_errors) = GBK.encode(&sanitized);
    if !gbk_had_errors {
        return gbk_bytes.into_owned();
    }
    windows_bytes.into_owned()
}

fn requires_utf8_parameter(text: &str) -> bool {
    !text.is_ascii()
}

fn encode_utf8_parameter_value(text: &str) -> String {
    let bytes = text.as_bytes();
    let (value, _, _) = WINDOWS_1252.decode(bytes);
    value.into_owned()
}

#[cfg(test)]
mod tests {
    use super::{
        collect_sections, decode_single_byte_text, merge_local_libraries, normalize_lcsc_id,
        pcblib_records_from_library, read_pcblib_records, read_schlib_records,
        resolve_section_keys, schlib_file_header_bytes, schlib_record_from_component,
        schlib_storage_bytes, temp_path, write_pcblib_records, write_schlib_records, write_stream,
    };
    use crate::footprint::build_pcblib_from_payload;
    use crate::schlib::{
        SchlibMetadata, SchlibParameter, build_component_from_payload_with_metadata,
    };
    use cfb::CompoundFile;
    use serde_json::Value;
    use std::collections::HashMap;
    use std::fs::{self, File};

    const STEP_FIXTURE: &[u8] =
        b"ISO-10303-21;\nHEADER;\nENDSEC;\nDATA;\nENDSEC;\nEND-ISO-10303-21;\n";

    #[test]
    fn normalizes_lcsc_ids_case_insensitively() {
        assert_eq!(normalize_lcsc_id(" c2040 ").as_deref(), Some("C2040"));
        assert!(normalize_lcsc_id("RP2040").is_none());
    }

    #[test]
    fn decodes_legacy_gbk_component_names_from_pcblib_streams() {
        assert_eq!(decode_single_byte_text(&[0xB2, 0xE5, 0xBC, 0xFE]), "插件");
    }

    #[test]
    fn resolves_missing_section_key_by_unique_lcsc_suffix_after_exact_matches() {
        let path = temp_path("npnp_missing_pcblib_section_key", "PcbLib");
        let logical_names = vec![
            "插件,D8xL9mm_C171434".to_string(),
            "U63D2U4EF6,D8xL9mm_C171434".to_string(),
        ];
        let derived = collect_sections(logical_names.iter().map(String::as_str));
        let file = File::create(&path).expect("create compound file");
        let mut compound = CompoundFile::create(file).expect("create compound storage");
        for section in ["2__t,D8xL9mm_C171434", "U63D2U4EF6,D8xL9mm_C171434"] {
            compound
                .create_storage(&format!("/{section}/"))
                .expect("create component storage");
            write_stream(&mut compound, &format!("/{section}/Header"), &[1, 0, 0, 0])
                .expect("write component header");
        }
        compound.flush().expect("flush compound");
        drop(compound);

        let file = File::open(&path).expect("open compound file");
        let mut compound = CompoundFile::open(file).expect("open compound storage");
        let resolved = resolve_section_keys(
            &mut compound,
            &logical_names,
            &HashMap::new(),
            &derived,
            "Header",
        )
        .expect("resolve component storages");
        assert_eq!(
            resolved,
            [
                "2__t,D8xL9mm_C171434".to_string(),
                "U63D2U4EF6,D8xL9mm_C171434".to_string(),
            ]
        );
        drop(compound);
        fs::remove_file(path).ok();
    }

    #[test]
    fn resolves_sanitized_storage_without_stealing_exact_names() {
        let path = temp_path("npnp_punctuation", "PcbLib");
        let mut compound = CompoundFile::create(File::create(&path).unwrap()).unwrap();
        compound.create_storage("/QFN_40L(5_5)/").unwrap();
        write_stream(&mut compound, "/QFN_40L(5_5)/Header", &[1,0,0,0]).unwrap();
        let mut resolve = |names: &[String]| {
            let derived = collect_sections(names.iter().map(String::as_str));
            resolve_section_keys(&mut compound, names, &HashMap::new(), &derived, "Header")
        };
        let name = "QFN_40L(5*5)".to_string();
        assert_eq!(resolve(std::slice::from_ref(&name)).unwrap(), ["QFN_40L(5_5)"]);
        assert!(resolve(&[name.clone(), "QFN_40L(5_5)".into()]).is_err());
        assert!(resolve(&[name, "QFN_40L(5?5)".into()]).is_err());
        drop(compound);
        std::fs::remove_file(path).unwrap();
    }

    #[test]
    fn resolves_double_misdecoded_gbk_library_names_to_unicode_storages() {
        let path = temp_path("npnp_legacy_gbk_section_key", "PcbLib");
        let logical_names = vec!["6PINÁ¬½ÓÆ÷".to_string(), "12pÁ¬½Ó¶Ë×Ó".to_string()];
        let derived = collect_sections(logical_names.iter().map(String::as_str));
        let file = File::create(&path).expect("create compound file");
        let mut compound = CompoundFile::create(file).expect("create compound storage");
        for section in ["6PIN连接器", "12p连接端子"] {
            compound
                .create_storage(&format!("/{section}/"))
                .expect("create component storage");
            write_stream(&mut compound, &format!("/{section}/Header"), &[1, 0, 0, 0])
                .expect("write component header");
        }
        compound.flush().expect("flush compound");
        drop(compound);

        let file = File::open(&path).expect("open compound file");
        let mut compound = CompoundFile::open(file).expect("open compound file");
        let resolved = resolve_section_keys(
            &mut compound,
            &logical_names,
            &HashMap::new(),
            &derived,
            "Header",
        )
        .expect("resolve repaired component storages");
        assert_eq!(resolved, ["6PIN连接器".to_string(), "12p连接端子".to_string()]);
        drop(compound);
        fs::remove_file(path).ok();
    }

    #[test]
    fn resolves_unicode_library_names_to_misdecoded_gbk_storages() {
        let path = temp_path("npnp_unicode_gbk_section_key", "PcbLib");
        let logical_names = vec!["6p连接端子".to_string(), "12p连接端子".to_string()];
        let derived = collect_sections(logical_names.iter().map(String::as_str));
        let file = File::create(&path).expect("create compound file");
        let mut compound = CompoundFile::create(file).expect("create compound storage");
        for section in ["6pÁ¬½Ó¶Ë×Ó", "12pÁ¬½Ó¶Ë×Ó"] {
            compound
                .create_storage(&format!("/{section}/"))
                .expect("create component storage");
            write_stream(&mut compound, &format!("/{section}/Header"), &[1, 0, 0, 0])
                .expect("write component header");
        }
        compound.flush().expect("flush compound");
        drop(compound);

        let file = File::open(&path).expect("open compound file");
        let mut compound = CompoundFile::open(file).expect("open compound file");
        let resolved = resolve_section_keys(
            &mut compound,
            &logical_names,
            &HashMap::new(),
            &derived,
            "Header",
        )
        .expect("resolve legacy component storages");
        assert_eq!(resolved, ["6pÁ¬½Ó¶Ë×Ó".to_string(), "12pÁ¬½Ó¶Ë×Ó".to_string()]);
        drop(compound);
        fs::remove_file(path).ok();
    }

    #[test]
    fn schlib_records_round_trip_component_identity() {
        let payload: Value =
            serde_json::from_str(include_str!("../tests/fixtures/easyeda_symbol.json"))
                .expect("symbol fixture");
        let make_component = |name: &str, component_id: &str| {
            let metadata = SchlibMetadata {
                description: Some("Roundtrip component".to_string()),
                designator: Some("U?".to_string()),
                comment: Some(name.to_string()),
                parameters: vec![SchlibParameter {
                    name: "NPNP_COMPONENT_ID".to_string(),
                    value: component_id.to_string(),
                }],
                footprint_model_name: None,
                footprint_library_file: None,
                ..SchlibMetadata::default()
            };
            build_component_from_payload_with_metadata(&payload, name, &metadata)
                .expect("build component")
        };

        let record_a = schlib_record_from_component(&make_component("COMP_A", "C2040"))
            .expect("capture SchLib record");
        let record_b = schlib_record_from_component(&make_component("COMP_B", "C42"))
            .expect("capture SchLib record");
        assert_eq!(record_a.identity.as_deref(), Some("C2040"));
        assert_eq!(record_b.identity.as_deref(), Some("C42"));

        let path = temp_path("npnp_merge_schlib_roundtrip", "SchLib");
        write_schlib_records(&[record_a, record_b], &path).expect("write merged SchLib");
        let records = read_schlib_records(&path).expect("read merged SchLib");
        assert_eq!(records.len(), 2);
        assert_eq!(records[0].name, "COMP_A");
        assert_eq!(records[0].identity.as_deref(), Some("C2040"));
        assert_eq!(records[1].name, "COMP_B");
        assert_eq!(records[1].identity.as_deref(), Some("C42"));
        fs::remove_file(path).ok();
    }

    #[test]
    fn schlib_records_round_trip_non_ascii_component_name() {
        let payload: Value =
            serde_json::from_str(include_str!("../tests/fixtures/easyeda_symbol.json"))
                .expect("symbol fixture");
        let non_ascii_name = "SMD7525-32\u{03A9}";
        let metadata = SchlibMetadata {
            description: Some("Non ASCII component".to_string()),
            designator: Some("BUZZER?".to_string()),
            comment: Some(non_ascii_name.to_string()),
            parameters: vec![SchlibParameter {
                name: "NPNP_COMPONENT_ID".to_string(),
                value: "C50387083".to_string(),
            }],
            footprint_model_name: None,
            footprint_library_file: None,
            ..SchlibMetadata::default()
        };
        let ascii_metadata = SchlibMetadata {
            description: Some("ASCII component".to_string()),
            designator: Some("U?".to_string()),
            comment: Some("COMP_A".to_string()),
            parameters: vec![SchlibParameter {
                name: "NPNP_COMPONENT_ID".to_string(),
                value: "C2040".to_string(),
            }],
            footprint_model_name: None,
            footprint_library_file: None,
            ..SchlibMetadata::default()
        };
        let ascii_component =
            build_component_from_payload_with_metadata(&payload, "COMP_A", &ascii_metadata)
                .expect("build ASCII component");
        let component =
            build_component_from_payload_with_metadata(&payload, non_ascii_name, &metadata)
                .expect("build component");

        let record = schlib_record_from_component(&component).expect("capture SchLib record");
        assert_eq!(record.name, non_ascii_name);
        assert_eq!(record.identity.as_deref(), Some("C50387083"));
        let ascii_record =
            schlib_record_from_component(&ascii_component).expect("capture ASCII SchLib record");

        let path = temp_path("npnp_merge_schlib_non_ascii", "SchLib");
        write_schlib_records(&[ascii_record, record], &path).expect("write merged SchLib");
        let records = read_schlib_records(&path).expect("read merged SchLib");
        assert_eq!(records.len(), 2);
        assert_eq!(records[0].name, "COMP_A");
        assert_eq!(records[0].identity.as_deref(), Some("C2040"));
        assert_eq!(records[1].name, non_ascii_name);
        assert_eq!(records[1].identity.as_deref(), Some("C50387083"));
        fs::remove_file(path).ok();
    }

    #[test]
    fn schlib_records_read_legacy_space_section_name_without_section_keys() {
        let payload: Value =
            serde_json::from_str(include_str!("../tests/fixtures/easyeda_symbol.json"))
                .expect("symbol fixture");
        let name = "0.5-8P CTSJ-H2.0 119";
        let metadata = SchlibMetadata {
            description: Some("Legacy space section".to_string()),
            designator: Some("J?".to_string()),
            comment: Some(name.to_string()),
            parameters: vec![SchlibParameter {
                name: "NPNP_COMPONENT_ID".to_string(),
                value: "C424242".to_string(),
            }],
            footprint_model_name: None,
            footprint_library_file: None,
            ..SchlibMetadata::default()
        };
        let component = build_component_from_payload_with_metadata(&payload, name, &metadata)
            .expect("build component");
        let record = schlib_record_from_component(&component).expect("capture SchLib record");

        let path = temp_path("npnp_merge_schlib_legacy_space", "SchLib");
        let file = File::create(&path).expect("create legacy SchLib");
        let mut compound = cfb::CompoundFile::create(file).expect("create compound");
        write_stream(
            &mut compound,
            "/FileHeader",
            &schlib_file_header_bytes(std::slice::from_ref(&record)),
        )
        .expect("write header");
        compound
            .create_storage(&format!("/{name}/"))
            .expect("create legacy storage");
        write_stream(&mut compound, &format!("/{name}/Data"), &record.data).expect("write data");
        write_stream(&mut compound, "/Storage", &schlib_storage_bytes()).expect("write storage");
        compound.flush().expect("flush compound");
        drop(compound);

        let records = read_schlib_records(&path).expect("read legacy SchLib");
        assert_eq!(records.len(), 1);
        assert_eq!(records[0].name, name);
        assert_eq!(records[0].identity.as_deref(), Some("C424242"));
        fs::remove_file(path).ok();
    }

    #[test]
    fn pcb_storage_alias_preserves_pattern_and_id_count() {
        let payload = serde_json::from_str(include_str!("../tests/fixtures/easyeda_footprint.json")).unwrap();
        let library = build_pcblib_from_payload(&payload, "QFN_40L(5*5)", None).unwrap();
        let mut records = pcblib_records_from_library(&library).unwrap();
        records.components[0].name = "QFN_40L(5*5)".into();
        records.components[0].unique_id_primitive_information.clear();
        let path = temp_path("npnp_storage_alias", "PcbLib");
        write_pcblib_records(&records, &path).unwrap();
        let mut file = CompoundFile::open(File::open(&path).unwrap()).unwrap();
        assert_eq!(super::read_pcblib_section_keys(&mut file).unwrap()["QFN_40L(5*5)"], "QFN_40L(5_5)");
        assert_eq!(super::read_stream_bytes(&mut file, "/QFN_40L(5_5)/UniqueIdPrimitiveInformation/Header").unwrap(), [0; 4]);
        assert_eq!(read_pcblib_records(&path).unwrap().components[0].name, "QFN_40L(5*5)");
        drop(file);
        fs::remove_file(path).unwrap();
    }

    #[test]
    fn pcblib_records_round_trip_component_streams() {
        let payload: Value =
            serde_json::from_str(include_str!("../tests/fixtures/easyeda_footprint.json"))
                .expect("footprint fixture");
        let library = build_pcblib_from_payload(&payload, "插件,D12.5xL21mm", Some(STEP_FIXTURE))
            .expect("build footprint library");
        let records = pcblib_records_from_library(&library).expect("capture PcbLib records");
        assert_eq!(records.components.len(), 1);
        assert_eq!(records.models.len(), 1);

        let path = temp_path("npnp_merge_pcblib_roundtrip", "PcbLib");
        write_pcblib_records(&records, &path).expect("write merged PcbLib");
        let round_trip = read_pcblib_records(&path).expect("read merged PcbLib");
        assert_eq!(round_trip.components.len(), 1);
        assert_eq!(round_trip.components[0].name, "插件,D12.5xL21mm");
        assert_eq!(round_trip.models.len(), 1);
        fs::remove_file(path).ok();
    }

    #[test]
    fn share_only_matching_pads_and_embedded_step() {
        let payload: Value = serde_json::from_str(include_str!("../tests/fixtures/easyeda_footprint.json")).unwrap();
        let make = |name: &str| build_pcblib_from_payload(&payload, name, Some(STEP_FIXTURE)).unwrap();
        let existing = pcblib_records_from_library(&make("0603-A")).unwrap();
        let metadata = SchlibMetadata {
            footprint_model_name: Some("0603-longer-B".into()),
            footprint_library_file: Some("LCSC2AD.PcbLib".into()),
            ..Default::default()
        };
        let symbol: Value = serde_json::from_str(include_str!("../tests/fixtures/easyeda_symbol.json")).unwrap();
        let part = build_component_from_payload_with_metadata(&symbol,"R_B",&metadata).unwrap();
        let mut symbol = [schlib_record_from_component(&part).unwrap()];
        let mut library = make("0603-longer-B");
        let mut incoming = pcblib_records_from_library(&library).unwrap();
        let mut different_step = incoming.clone();
        different_step.models[0].stream.push(1);
        assert!(super::reuse::resolve(&existing,&mut different_step,&mut symbol).unwrap().is_none());
        library.components[0].pads[0].designator = "X".into();
        let mut different_pin = pcblib_records_from_library(&library).unwrap();
        assert!(super::reuse::resolve(&existing,&mut different_pin,&mut symbol).unwrap().is_none());
        assert_eq!(super::reuse::resolve(&existing,&mut incoming,&mut symbol).unwrap().unwrap().1,"0603-A");
        assert!(super::reuse::linked(&symbol[0],"0603-A"));
        assert!(incoming.components.is_empty() && incoming.models.is_empty());
    }

    #[test]
    fn local_merge_appends_and_replaces_matching_components() {
        let symbol_payload: Value =
            serde_json::from_str(include_str!("../tests/fixtures/easyeda_symbol.json"))
                .expect("symbol fixture");
        let footprint_payload: Value =
            serde_json::from_str(include_str!("../tests/fixtures/easyeda_footprint.json"))
                .expect("footprint fixture");
        let make_symbol = |name: &str, id: &str, description: &str| {
            let metadata = SchlibMetadata {
                description: Some(description.to_string()),
                designator: Some("U?".to_string()),
                comment: Some(name.to_string()),
                parameters: vec![SchlibParameter {
                    name: "NPNP_COMPONENT_ID".to_string(),
                    value: id.to_string(),
                }],
                footprint_model_name: Some(format!("FP_{id}")),
                footprint_library_file: Some("LCSC2AD.PcbLib".to_string()),
                ..SchlibMetadata::default()
            };
            build_component_from_payload_with_metadata(&symbol_payload, name, &metadata)
                .expect("build component")
        };

        let existing_sch = temp_path("npnp_local_existing", "SchLib");
        let existing_pcb = temp_path("npnp_local_existing", "PcbLib");
        let incoming_sch = temp_path("npnp_local_incoming", "SchLib");
        let incoming_pcb = temp_path("npnp_local_incoming", "PcbLib");
        let output_sch = temp_path("npnp_local_output", "SchLib");
        let output_pcb = temp_path("npnp_local_output", "PcbLib");

        let existing_record = schlib_record_from_component(&make_symbol("COMP_A", "C2040", "v1"))
            .expect("existing SchLib record");
        write_schlib_records(&[existing_record], &existing_sch).expect("existing SchLib");
        let existing_footprint =
            build_pcblib_from_payload(&footprint_payload, "FP_C2040", Some(STEP_FIXTURE))
                .expect("existing footprint");
        write_pcblib_records(
            &pcblib_records_from_library(&existing_footprint).expect("existing PcbLib records"),
            &existing_pcb,
        )
        .expect("existing PcbLib");

        let replacement = schlib_record_from_component(&make_symbol("COMP_A", "C2040", "v2"))
            .expect("replacement record");
        let appended = schlib_record_from_component(&make_symbol("COMP_B", "C42", "new"))
            .expect("appended record");
        write_schlib_records(&[replacement, appended], &incoming_sch).expect("incoming SchLib");
        let mut incoming_records = pcblib_records_from_library(
            &build_pcblib_from_payload(&footprint_payload, "FP_C2040", Some(STEP_FIXTURE))
                .expect("replacement footprint"),
        )
        .expect("replacement PcbLib records");
        let second_records = pcblib_records_from_library(
            &build_pcblib_from_payload(&footprint_payload, "FP_C42", Some(STEP_FIXTURE))
                .expect("appended footprint"),
        )
        .expect("appended PcbLib records");
        incoming_records
            .components
            .extend(second_records.components);
        incoming_records.models.extend(second_records.models);
        write_pcblib_records(&incoming_records, &incoming_pcb).expect("incoming PcbLib");

        let summary = merge_local_libraries(
            Some(&existing_sch),
            Some(&existing_pcb),
            &incoming_sch,
            &incoming_pcb,
            &output_sch,
            &output_pcb,
            true,
        )
        .expect("merge local libraries");
        assert_eq!(summary.schematic_components, 2);
        assert_eq!(summary.pcb_components, 2);
        assert_eq!(summary.models, 2);
        let schematic = read_schlib_records(&output_sch).expect("read merged SchLib");
        assert_eq!(
            schematic
                .iter()
                .filter(|record| record.identity.as_deref() == Some("C2040"))
                .count(),
            1
        );
        assert!(
            schematic
                .iter()
                .any(|record| record.identity.as_deref() == Some("C42"))
        );
        let pcb = read_pcblib_records(&output_pcb).expect("read merged PcbLib");
        assert_eq!(
            pcb.components
                .iter()
                .filter(|record| record.name == "FP_C2040")
                .count(),
            1
        );
        assert!(pcb.components.iter().any(|record| record.name == "FP_C42"));

        let selected = super::merge_selected_libraries(None, None, &incoming_sch, &incoming_pcb,
            &output_sch, &output_pcb, false, Some(("COMP_B", "FP_C42")), false).unwrap();
        assert_eq!(selected.schematic_components, 1);
        assert_eq!(selected.pcb_components, 1);
        assert_eq!(selected.models, 1);
        assert_eq!(read_pcblib_records(&output_pcb).unwrap().components[0].name, "FP_C42");
        assert!(super::merge_selected_libraries(None, None, &incoming_sch, &incoming_pcb,
            &output_sch, &output_pcb, false, Some(("MISSING", "FP_C42")), false).is_err());

        for path in [
            existing_sch,
            existing_pcb,
            incoming_sch,
            incoming_pcb,
            output_sch,
            output_pcb,
        ] {
            fs::remove_file(path).ok();
        }
    }
}
