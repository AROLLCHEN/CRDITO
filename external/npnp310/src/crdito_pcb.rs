// CRDITO adapter for npnp by Ref42, v3.1.0 (75484d2).
// Original: https://github.com/ref42/npnp — see LICENSE.
// Source snapshot: https://github.com/kurveno/npnp
use clap::Parser;
use npnp::{footprint, pcblib};
use std::{env, fs, path::Path};
mod studio_preview;

fn main() -> Result<(), Box<dyn std::error::Error>> {
    let all: Vec<_> = env::args().skip(1).collect();
    match all.as_slice() {
        [mode, symbol, footprint, name, output] if mode == "--native-preview" => {
            return studio_preview::render(Path::new(symbol),Path::new(footprint),name,Path::new(output));
        }
        [mode,id,source,output] if mode == "--capture-preview" => {
            let xml = tokio::runtime::Builder::new_current_thread().enable_all().build()?.block_on(
                npnp::cadence::workflow::preview_package(id,Path::new(source)))?;
            fs::write(output,xml)?;
            return Ok(());
        }
        [mode, input, output, language, parallel, step, keep, extra @ ..]
            if (mode == "--cadence" && extra.is_empty()) || (mode == "--cadence-source" && extra.len() <= 1) => {
            use npnp::cadence::{CadenceBatchOptions, CadenceExportOptions, workflow::export_with_sources};
            use std::sync::Arc;
            let models = Arc::new(npnp::step_model::ModelCleanup::new(keep != "keep"));
            let options = CadenceBatchOptions {
                ids: fs::read_to_string(input)?.lines().map(str::to_owned).collect(),
                output: output.into(), library_name: "CRDITO".into(),
                export: CadenceExportOptions {
                    symbol: true, footprint: true, model_3d: step == "step",
                    full: false, force: false,
                },
                english_metadata: language == "en", parallel: parallel.parse()?,
                continue_on_error: true, append: false, models: models.clone(), progress: None,
            };
            let sources = match extra.first() {
                Some(path) => Some(serde_json::from_slice(&fs::read(path)?)?),
                None => None,
            };
            let summary = tokio::runtime::Runtime::new()?.block_on(
                export_with_sources(options, mode == "--cadence-source", sources))?;
            println!("{}", serde_json::json!({
                "Errors": summary.failed_ids.iter().zip(summary.failure_details.iter()).collect::<std::collections::BTreeMap<_,_>>(),
                "Symbols": summary.symbols_written, "Footprints": summary.footprints_written,
                "Models": summary.models_written, "Missing": summary.models_missing,
                "Notes": summary.notes, "Kept": models.parts_with_logo()
            }));
            return Ok(());
        }
        [mode, input, output] if mode == "--clean-step" => {
            use npnp::step_logo::{strip_logo, LogoOutcome};
            let data = fs::read(input)?;
            let (rebuilt, outcome) = strip_logo(&data);
            fs::write(output, rebuilt.as_deref().unwrap_or(&data))?;
            println!("{}", match outcome {
                LogoOutcome::Removed(_) => "removed",
                LogoOutcome::NotFound => "absent",
                LogoOutcome::Kept => "kept",
                LogoOutcome::Unreadable => "unreadable",
            });
            return Ok(());
        }
        [mode, id] if mode == "--english" => {
            let runtime = tokio::runtime::Builder::new_current_thread().enable_all().build()?;
            let product = runtime.block_on(async {
                npnp::LcscClient::new().product_detail_optional(id).await
            }).filter(|p| p.sku.eq_ignore_ascii_case(id)).ok_or("English metadata unavailable")?;
            let properties: std::collections::BTreeMap<_, _> = product.properties.into_iter()
                .map(|p| (p.name, p.value)).collect();
            println!("{}", serde_json::json!({
                "Description": product.description, "Manufacturer": product.manufacturer,
                "Category": product.category, "Datasheet": product.datasheet_url,
                "Properties": properties
            }));
            return Ok(());
        }
        _ => {}
    }
    let mut commands = all.splitn(2, |arg| arg == "--schlib");
    let args = commands.next().unwrap();
    if !(3..=5).contains(&args.len()) {
        return Err("expected input, name, output and optional STEP".into());
    }
    // Keep CRDITO's multi-unit layout and link fields in the same process.
    if let Some(sch) = commands.next() {
        let cli = crdito_legacy::Cli::try_parse_from(
            std::iter::once("crdito").chain(sch.iter().map(String::as_str)),
        )?;
        let Some(crdito_legacy::Commands::ExportSchlibSource {
            input, component_name, footprint_model_name, footprint_library_file,
            description, metadata_json, show_designator, show_comment, show_pin_names,
            show_pin_numbers, output, force,
        }) = cli.command else { return Err("expected SchLib source".into()) };
        crdito_legacy::workflow::export_schlib_from_source_file_with_footprint(
            &input, &component_name, footprint_model_name.as_deref(),
            footprint_library_file.as_deref(), description.as_deref(), metadata_json.as_deref(),
            show_designator, show_comment, show_pin_names, show_pin_numbers, &output, force,
        )?;
    }
    let rows = fs::read_to_string(&args[0])?;
    let mut payload = serde_json::json!({"dataStr": rows.trim_start_matches('\u{feff}')});
    let step = args.get(3).map(fs::read).transpose()?;
    let mut lib = footprint::build_pcblib_from_payload_with_model(
        &payload, &args[1], step.as_deref().map(pcblib::ModelData::spill_copy),
    )?;
    if let Some(transform) = args.get(4) {
        payload["result"] = serde_json::json!({"dataStr":payload["dataStr"],
            "model_3d":{"title":args[1],"uri":"embedded-step","transform":transform}});
        let original = crdito_legacy::footprint::build_pcblib_from_payload(
            &payload, &args[1], step.as_deref())?;
        let old = original.components[0].bodies.first().ok_or("missing placement")?;
        let body = lib.components[0].bodies.first_mut().ok_or("missing body")?;
        body.model_2d_location = pcblib::CoordPoint::new(old.model_2d_location.x, old.model_2d_location.y);
        body.model_id.clone_from(&old.model_id);
        body.model_3d_rot_x = old.model_3d_rot_x;
        body.model_3d_rot_y = old.model_3d_rot_y;
        body.model_3d_rot_z = old.model_3d_rot_z;
        body.model_3d_dz_raw = old.model_3d_dz_raw;
        let model = &mut lib.models[0];
        model.id.clone_from(&old.model_id);
        model.rotation_x = original.models[0].rotation_x;
        model.rotation_y = original.models[0].rotation_y;
        model.rotation_z = original.models[0].rotation_z;
        model.dz_raw = original.models[0].dz_raw;
    }
    pcblib::write_pcblib(&lib, Path::new(&args[2]))?;
    Ok(())
}
