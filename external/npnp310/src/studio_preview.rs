//! CRDITO preview: serialize the actual two encoder models without producing a library.
//! Wire format shared with the Apache-licensed legacy npnp preview.rs.
use serde_json::{json,Value};
use std::{fs,path::Path};

pub fn render(symbol:&Path, footprint:&Path, name:&str, output:&Path)->Result<(),Box<dyn std::error::Error>> {
    let data = |path:&Path| -> std::io::Result<Value> {
        Ok(json!({"dataStr":fs::read_to_string(path)?.trim_start_matches('\u{feff}')}))
    };
    let schematic=crdito_legacy::schlib::build_preview_scene_from_payload(&data(symbol)?, name)?;
    let library=npnp::footprint::build_pcblib_from_payload_with_model(&data(footprint)?, name, None)?;
    let board=library.components.first().ok_or("missing footprint")?;
    let scene=json!({"schema_version":1, "coordinate_system":"altium-raw-y-up",
        "schematic":schematic,"footprint":footprint_json(board)});
    fs::write(output,serde_json::to_vec(&scene)?)?;
    Ok(())
}

fn footprint_json(component: &npnp::pcblib::PcbComponent) -> Value {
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

fn point_json(point: npnp::pcblib::CoordPoint) -> Value {
    json!({ "x": point.x, "y": point.y })
}
