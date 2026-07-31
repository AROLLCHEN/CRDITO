use std::fs;
use std::path::{Path, PathBuf};

use serde_json::{Value, json};

use crate::error::Result;
use crate::footprint::build_pcblib_from_payload;
use crate::schlib::build_preview_scene_from_payload;

/// Writes a compact JSON scene from the same converted primitives that are
/// serialized into SchLib/PcbLib. This is intentionally source-file based so
/// the desktop app previews the exact cached EasyEDA revision it will export.
pub fn export_preview_scene_from_source_files(
    symbol_input: &Path,
    footprint_input: &Path,
    component_name: &str,
    output: &Path,
    force: bool,
) -> Result<PathBuf> {
    if output.exists() && !force {
        return Ok(output.to_path_buf());
    }

    let symbol_payload = json!({ "dataStr": fs::read_to_string(symbol_input)? });
    let footprint_payload = json!({ "dataStr": fs::read_to_string(footprint_input)? });
    let schematic = build_preview_scene_from_payload(&symbol_payload, component_name)?;
    let footprint_library = build_pcblib_from_payload(&footprint_payload, component_name, None)?;
    let footprint = footprint_library.components.first().map(footprint_json);
    let document = json!({
        "schema_version": 1,
        "coordinate_system": "altium-raw-y-up",
        "schematic": schematic,
        "footprint": footprint
    });

    if let Some(parent) = output.parent().filter(|path| !path.as_os_str().is_empty()) {
        fs::create_dir_all(parent)?;
    }
    fs::write(output, serde_json::to_vec_pretty(&document)?)?;
    Ok(output.to_path_buf())
}

fn footprint_json(component: &crate::pcblib::PcbComponent) -> Value {
    json!({
        "name": component.name,
        "description": component.description,
        "pads": component.pads.iter().map(|pad| json!({
            "designator": pad.designator,
            "location": point_json(pad.location),
            "size_top": point_json(pad.size_top),
            "size_middle": point_json(pad.size_middle),
            "size_bottom": point_json(pad.size_bottom),
            "hole_size": pad.hole_size_raw,
            "shape_top": pad.shape_top,
            "shape_middle": pad.shape_middle,
            "shape_bottom": pad.shape_bottom,
            "rotation": pad.rotation,
            "plated": pad.is_plated,
            "layer": pad.layer,
            "hole_type": pad.hole_type,
            "hole_slot_length": pad.hole_slot_length_raw,
            "hole_rotation": pad.hole_rotation,
            "corner_radius_percentage": pad.corner_radius_percentage
        })).collect::<Vec<_>>(),
        "tracks": component.tracks.iter().map(|track| json!({
            "layer": track.layer,
            "start": point_json(track.start),
            "end": point_json(track.end),
            "width": track.width_raw
        })).collect::<Vec<_>>(),
        "arcs": component.arcs.iter().map(|arc| json!({
            "layer": arc.layer,
            "center": point_json(arc.center),
            "radius": arc.radius_raw,
            "start_angle": arc.start_angle,
            "end_angle": arc.end_angle,
            "width": arc.width_raw
        })).collect::<Vec<_>>(),
        "regions": component.regions.iter().map(|region| json!({
            "layer": region.layer,
            "outline": region.outline.iter().copied().map(point_json).collect::<Vec<_>>(),
            "kind": region.kind,
            "name": region.name,
            "additional_params": region.additional_params
        })).collect::<Vec<_>>()
    })
}

fn point_json(point: crate::pcblib::CoordPoint) -> Value {
    json!({ "x": point.x, "y": point.y })
}

#[cfg(test)]
mod tests {
    use super::export_preview_scene_from_source_files;
    use serde_json::Value;
    use std::fs;
    use std::path::PathBuf;
    use std::time::{SystemTime, UNIX_EPOCH};

    #[test]
    fn exports_post_conversion_symbol_and_footprint_primitives() {
        let root = temp_dir();
        fs::create_dir_all(&root).unwrap();
        let symbol = root.join("symbol.jsonl");
        let footprint = root.join("footprint.jsonl");
        let output = root.join("preview.json");
        fs::write(
            &symbol,
            r#"["DOCTYPE","SYMBOL","1.1"]
["PART","U.1",{"BBOX":[-10,-10,10,10]}]
["ATTR","root-designator","","Designator","U?",false,true,0,0,0,"st3",0]
["RECT","body",-10,-10,10,10,0,0,0,"st1",0]
["PIN","p1",1,null,-20,0,10,0,null,0,0,1]
["ATTR","p1n","p1","NAME","IN",false,true,-5,0,0,"st3",0]
["ATTR","p1d","p1","NUMBER","1",false,true,-10,0,0,"st4",0]"#,
        )
        .unwrap();
        fs::write(
            &footprint,
            r#"["DOCTYPE","FOOTPRINT","1.8"]
["PAD","e1",0,"",1,"1",0,0,0,null,["RECT",30,40],[],0,0,0,1]
["ARC","a1",0,"",3,2,0,0,20,0,180]
["FILL","internal-mark",0,"",49,0.2,0,[["CIRCLE",-15,-20,2.361]],0]"#,
        )
        .unwrap();

        export_preview_scene_from_source_files(&symbol, &footprint, "TEST", &output, true).unwrap();
        let scene: Value = serde_json::from_slice(&fs::read(&output).unwrap()).unwrap();

        assert_eq!(scene["schema_version"], 1);
        assert_eq!(scene["schematic"]["designator"]["text"], "U?");
        assert_eq!(
            scene["schematic"]["designator"]["location"]["x"],
            -2_000_000
        );
        assert_eq!(scene["schematic"]["designator"]["location"]["y"], 1_500_000);
        assert_eq!(scene["schematic"]["designator"]["color_bgr"], 8_388_608);
        assert_eq!(scene["schematic"]["comment"]["text"], "TEST");
        assert_eq!(scene["schematic"]["comment"]["color_bgr"], 8_388_608);
        assert_eq!(scene["schematic"]["pins"].as_array().unwrap().len(), 1);
        assert_eq!(scene["footprint"]["pads"].as_array().unwrap().len(), 1);
        assert_eq!(scene["footprint"]["arcs"].as_array().unwrap().len(), 1);
        assert_eq!(scene["footprint"]["regions"].as_array().unwrap().len(), 1);
        assert!(scene["footprint"]["regions"][0]["layer"] != 33);

        fs::remove_dir_all(root).ok();
    }

    fn temp_dir() -> PathBuf {
        let nonce = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        std::env::temp_dir().join(format!("npnp_preview_{nonce}"))
    }
}
