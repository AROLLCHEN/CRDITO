use std::fs::{self, File};
use std::io::Read;
use std::path::Path;
use std::time::{SystemTime, UNIX_EPOCH};

use npnp::footprint::build_pcblib_from_payload;
use npnp::pcblib::write_pcblib;
use npnp::schlib::{
    SchlibMetadata, SchlibParameter, build_component_from_payload_with_metadata,
    write_schlib_library,
};
use npnp::workflow::{
    export_pcblib_from_source_file, export_schlib_from_source_file_with_footprint,
};
use serde_json::Value;

const STEP_FIXTURE: &[u8] = b"ISO-10303-21;\nHEADER;\nENDSEC;\nDATA;\nENDSEC;\nEND-ISO-10303-21;\n";

#[test]
fn fixture_payloads_write_openable_altium_stream_layouts() {
    let output_dir = temp_output_dir("fixture_payloads_write_openable_altium_stream_layouts");
    fs::create_dir_all(&output_dir).expect("create temp output dir");

    let symbol_payload: Value =
        serde_json::from_str(include_str!("fixtures/easyeda_symbol.json")).expect("symbol fixture");
    let footprint_payload: Value =
        serde_json::from_str(include_str!("fixtures/easyeda_footprint.json"))
            .expect("footprint fixture");

    let metadata = SchlibMetadata {
        description: Some("Regression component".to_string()),
        designator: Some("U?".to_string()),
        comment: Some("REGRESSION".to_string()),
        parameters: vec![SchlibParameter {
            name: "Footprint".to_string(),
            value: "REGRESSION_QFN".to_string(),
        }],
        footprint_model_name: Some("REGRESSION_QFN".to_string()),
        footprint_library_file: Some("Regression.PcbLib".to_string()),
        ..SchlibMetadata::default()
    };

    let component =
        build_component_from_payload_with_metadata(&symbol_payload, "REGRESSION_QFN", &metadata)
            .expect("build schematic component from fixture");
    let schlib_path = output_dir.join("Regression.SchLib");
    write_schlib_library(&[component], &schlib_path).expect("write SchLib fixture output");
    assert_cfb_stream_exists(&schlib_path, "/FileHeader");
    assert_cfb_stream_exists(&schlib_path, "/Storage");
    let schlib_data = read_cfb_stream_text(&schlib_path, "/REGRESSION_QFN/Data");
    assert!(schlib_data.contains("|LIBREFERENCE=REGRESSION_QFN|"));
    assert!(schlib_data.contains("|MODELTYPE=PCBLIB|"));
    assert!(schlib_data.contains("|MODELDATAFILEENTITY1=Regression.PcbLib|"));

    let pcblib =
        build_pcblib_from_payload(&footprint_payload, "REGRESSION_QFN", Some(STEP_FIXTURE))
            .expect("build PCB library from fixture");
    let pcb_component = pcblib
        .components
        .first()
        .expect("PCB fixture should produce a component");
    assert_eq!(pcb_component.pads.len(), 2);
    assert_eq!(pcb_component.tracks.len(), 1);
    assert_eq!(pcb_component.arcs.len(), 1);
    assert_eq!(pcb_component.regions.len(), 2);
    assert_eq!(pcb_component.bodies.len(), 1);
    assert_eq!(pcblib.models.len(), 1);

    let pcblib_path = output_dir.join("Regression.PcbLib");
    write_pcblib(&pcblib, &pcblib_path).expect("write PcbLib fixture output");
    assert_cfb_stream_exists(&pcblib_path, "/FileHeader");
    assert_cfb_stream_exists(&pcblib_path, "/Library/Data");
    assert_cfb_stream_exists(&pcblib_path, "/REGRESSION_QFN/Data");
    assert_cfb_stream_exists(&pcblib_path, "/Library/Models/0");

    fs::remove_dir_all(output_dir).ok();
}

#[test]
fn local_source_exports_preserve_requested_component_and_footprint_names() {
    let output_dir = temp_output_dir("local_source_exports_preserve_requested_names");
    fs::create_dir_all(&output_dir).expect("create temp output dir");
    let symbol_source =
        Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/multi_part_symbol.jsonl");
    let footprint_source = output_dir.join("footprint.jsonl");
    let footprint_payload: Value =
        serde_json::from_str(include_str!("fixtures/easyeda_footprint.json"))
            .expect("footprint fixture");
    let data_str = footprint_payload
        .get("result")
        .and_then(|value| value.get("dataStr"))
        .and_then(Value::as_str)
        .expect("footprint fixture dataStr");
    fs::write(&footprint_source, data_str).expect("write footprint source");
    let metadata_path = output_dir.join("metadata.json");
    fs::write(
        &metadata_path,
        r#"{"Description":"Source export description","LCSC Part Number":"C1521826","Manufacturer Part Number":"DEVICE"}"#,
    )
    .expect("write metadata");

    let schlib_path = export_schlib_from_source_file_with_footprint(
        &symbol_source,
        "DEVICE_C1521826",
        Some("FCBGA_484_C1521826"),
        Some("DEVICE_C1521826.PcbLib"),
        Some("Source export description"),
        Some(&metadata_path),
        Some(true),
        Some(false),
        Some(true),
        Some(true),
        &output_dir,
        true,
    )
    .expect("export SchLib from local source");
    let pcblib_path = export_pcblib_from_source_file(
        &footprint_source,
        "FCBGA_484_C1521826",
        None,
        None,
        &output_dir,
        true,
    )
    .expect("export PcbLib from local source");

    let schlib_data = read_cfb_stream_text(&schlib_path, "/DEVICE_C1521826/Data");
    assert!(schlib_data.contains("|LIBREFERENCE=DEVICE_C1521826|"));
    assert!(schlib_data.contains("Source export description"));
    assert!(schlib_data.contains("LCSC Part Number"));
    assert!(schlib_data.contains("C1521826"));
    assert!(schlib_data.contains("Manufacturer Part Number"));
    assert!(schlib_data.contains("|MODELNAME=FCBGA_484_C1521826|"));
    assert!(schlib_data.contains("|MODELDATAFILEENTITY1=DEVICE_C1521826.PcbLib|"));
    assert_cfb_stream_exists(&pcblib_path, "/FCBGA_484_C1521826/Data");

    fs::remove_dir_all(output_dir).ok();
}

fn temp_output_dir(test_name: &str) -> std::path::PathBuf {
    let timestamp = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .expect("system clock should be after Unix epoch")
        .as_nanos();
    std::env::temp_dir().join(format!("npnp_{test_name}_{timestamp}"))
}

fn assert_cfb_stream_exists(path: &Path, stream_path: &str) {
    let file = File::open(path).expect("open compound file");
    let mut compound = cfb::CompoundFile::open(file).expect("open compound file structure");
    compound
        .open_stream(stream_path)
        .unwrap_or_else(|err| panic!("expected stream {stream_path}: {err}"));
}

fn read_cfb_stream_text(path: &Path, stream_path: &str) -> String {
    let file = File::open(path).expect("open compound file");
    let mut compound = cfb::CompoundFile::open(file).expect("open compound file structure");
    let mut stream = compound.open_stream(stream_path).expect("open stream");
    let mut data = Vec::new();
    stream.read_to_end(&mut data).expect("read stream");
    String::from_utf8_lossy(&data).into_owned()
}
