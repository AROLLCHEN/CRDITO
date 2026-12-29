#[path = "schlib_common.rs"]
#[allow(dead_code)]
mod common;

use std::collections::{HashMap, HashSet};
use std::fs::File;
use std::io::Write;
use std::path::Path;

use serde_json::Value;

use crate::error::Result;
use crate::util::{nested_string, normalize_pin_name, zlib_store};

const WHITE_BGR: i32 = 0xFFFFFF;
const BODY_LINE_WIDTH_INDEX: i32 = 1;
const GRAPHIC_LINE_WIDTH_INDEX: i32 = 1;
const PIN_LENGTH_UNITS: f64 = 20.0;
const PIN_ELECTRICAL_PASSIVE: u8 = 4;
const DESIGNATOR_MARGIN_UNITS: f64 = 5.0;
const COMMENT_MARGIN_UNITS: f64 = 5.0;
const DEFAULT_TEXT_HEIGHT_UNITS: f64 = 10.0;
const DEFAULT_TEXT_WIDTH_UNITS: f64 = 6.0;
const WIDE_TEXT_WIDTH_UNITS: f64 = 10.0;
const TEXT_BOUNDS_PADDING_UNITS: f64 = 2.0;

#[derive(Debug, Clone, Default)]
pub struct SchlibMetadata {
    pub description: Option<String>,
    pub designator: Option<String>,
    pub comment: Option<String>,
    pub show_designator: Option<bool>,
    pub show_comment: Option<bool>,
    pub show_pin_names: Option<bool>,
    pub show_pin_designators: Option<bool>,
    pub parameters: Vec<SchlibParameter>,
    pub footprint_model_name: Option<String>,
    pub footprint_library_file: Option<String>,
}

#[derive(Debug, Clone)]
pub struct SchlibParameter {
    pub name: String,
    pub value: String,
}

pub fn write_schlib_from_payload(
    payload: &Value,
    component_name: &str,
    output_path: &Path,
) -> Result<()> {
    write_schlib_from_payload_with_metadata(
        payload,
        component_name,
        &SchlibMetadata::default(),
        output_path,
    )
}

pub fn write_schlib_from_payload_with_metadata(
    payload: &Value,
    component_name: &str,
    metadata: &SchlibMetadata,
    output_path: &Path,
) -> Result<()> {
    let component = build_component_from_payload_with_metadata(payload, component_name, metadata)?;
    write_schlib_library(std::slice::from_ref(&component), output_path)
}

pub fn build_component_from_payload(payload: &Value, component_name: &str) -> Result<Component> {
    build_component_from_payload_with_metadata(payload, component_name, &SchlibMetadata::default())
}

pub fn build_component_from_payload_with_metadata(
    payload: &Value,
    component_name: &str,
    metadata: &SchlibMetadata,
) -> Result<Component> {
    build_component(payload, component_name, metadata)
}

/// Returns the exact primitives produced by the SchLib conversion pipeline.
/// Coordinates are Altium raw schematic coordinates, so the desktop renderer
/// does not need to repeat any EasyEDA orientation or pagination rules.
pub fn build_preview_scene_from_payload(payload: &Value, component_name: &str) -> Result<Value> {
    let component = build_component_from_payload(payload, component_name)?;
    Ok(serde_json::json!({
        "name": component.name,
        "part_count": component.part_count,
        "designator": {
            "text": component.designator_text,
            "location": {
                "x": component.designator_location.x_raw,
                "y": component.designator_location.y_raw
            },
            "color_bgr": 8388608
        },
        "comment": {
            "text": component.comment_text,
            "location": {
                "x": component.comment_location.x_raw,
                "y": component.comment_location.y_raw
            },
            "color_bgr": 8388608
        },
        "pins": component.pins.iter().map(|pin| serde_json::json!({
            "designator": pin.designator,
            "name": pin.name,
            "location": { "x": pin.location.x_raw, "y": pin.location.y_raw },
            "length": pin.length_raw,
            "orientation": pin.orientation,
            "electrical_type": pin.electrical_type,
            "show_name": pin.show_name,
            "show_designator": pin.show_designator,
            "color_bgr": pin.color_bgr,
            "part": pin.owner_part_id
        })).collect::<Vec<_>>(),
        "rectangles": component.rectangles.iter().map(|rectangle| serde_json::json!({
            "corner1": { "x": rectangle.corner1.x_raw, "y": rectangle.corner1.y_raw },
            "corner2": { "x": rectangle.corner2.x_raw, "y": rectangle.corner2.y_raw },
            "color_bgr": rectangle.color_bgr,
            "fill_color_bgr": rectangle.fill_color_bgr,
            "filled": rectangle.is_filled,
            "transparent": rectangle.is_transparent,
            "line_width": rectangle.line_width_index,
            "part": rectangle.owner_part_id
        })).collect::<Vec<_>>(),
        "polylines": component.polylines.iter().map(|polyline| serde_json::json!({
            "points": polyline.points.iter().map(|point| serde_json::json!({
                "x": point.x_raw,
                "y": point.y_raw
            })).collect::<Vec<_>>(),
            "color_bgr": polyline.color_bgr,
            "line_width": polyline.line_width_index,
            "part": polyline.owner_part_id
        })).collect::<Vec<_>>(),
        "arcs": component.arcs.iter().map(|arc| serde_json::json!({
            "center": { "x": arc.center.x_raw, "y": arc.center.y_raw },
            "radius": arc.radius_raw,
            "start_angle": arc.start_angle,
            "end_angle": arc.end_angle,
            "color_bgr": arc.color_bgr,
            "line_width": arc.line_width_index,
            "part": arc.owner_part_id
        })).collect::<Vec<_>>(),
        "ellipses": component.ellipses.iter().map(|ellipse| serde_json::json!({
            "center": { "x": ellipse.center.x_raw, "y": ellipse.center.y_raw },
            "radius_x": ellipse.radius_x_raw,
            "radius_y": ellipse.radius_y_raw,
            "color_bgr": ellipse.color_bgr,
            "fill_color_bgr": ellipse.fill_color_bgr,
            "filled": ellipse.is_filled,
            "transparent": ellipse.is_transparent,
            "line_width": ellipse.line_width_index,
            "part": ellipse.owner_part_id
        })).collect::<Vec<_>>(),
        "labels": component.labels.iter().map(|label| serde_json::json!({
            "text": label.text,
            "location": { "x": label.location.x_raw, "y": label.location.y_raw },
            "orientation": label.orientation,
            "color_bgr": label.color_bgr,
            "part": label.owner_part_id
        })).collect::<Vec<_>>()
    }))
}

fn build_component(
    payload: &Value,
    component_name: &str,
    metadata: &SchlibMetadata,
) -> Result<Component> {
    let rows = common::parse_easyeda_rows(payload)?;
    let mut parts: Vec<PartRaw> = Vec::new();
    let mut current_part_index = None;
    let mut attr_by_parent: HashMap<String, HashMap<String, String>> = HashMap::new();
    let mut root_attrs: HashMap<String, String> = HashMap::new();
    let mut global_bounds = common::OptionalBounds::default();

    for row in &rows {
        let Some(row_type) = row.first().and_then(Value::as_str) else {
            continue;
        };
        match row_type.trim().to_ascii_uppercase().as_str() {
            "PART" => {
                let bounds = common::part_bounds_from_row(row);
                if let Some(bounds) = bounds {
                    global_bounds.update_x(bounds.min_x_units, bounds.max_x_units);
                    global_bounds.update_y(bounds.min_y_units, bounds.max_y_units);
                }
                let owner_part_id = parts.len() as i32 + 1;
                parts.push(PartRaw::new(owner_part_id, bounds));
                current_part_index = Some(parts.len() - 1);
            }
            "ATTR" => {
                let parent = common::row_string(row, 2);
                let key = common::row_string(row, 3);
                if key.trim().is_empty() {
                    continue;
                }
                let key_upper = key.trim().to_ascii_uppercase();
                let value = common::row_string(row, 4);
                if parent.trim().is_empty() {
                    root_attrs.insert(key_upper, value);
                    continue;
                }
                let attrs = attr_by_parent.entry(parent.trim().to_string()).or_default();
                attrs.insert(key_upper.clone(), value);
                attrs.insert(
                    format!("{key_upper}__VISIBLE"),
                    common::row_bool(row, 6, true).to_string(),
                );
            }
            "PIN" => {
                let part_index = ensure_current_part_index(&mut parts, &mut current_part_index);
                let owner_part_id = parts[part_index].owner_part_id;
                let pin = PinRaw {
                    id: common::row_string(row, 1),
                    x_units: common::row_f64(row, 4, 0.0),
                    y_units: common::row_f64(row, 5, 0.0),
                    length_units: common::row_f64(row, 6, PIN_LENGTH_UNITS),
                    rotation_degrees: common::row_f64(row, 7, 0.0),
                    owner_part_id,
                };
                if pin.id.trim().is_empty() {
                    continue;
                }
                let (root_x_units, root_y_units) = pin_root_from_easyeda(&pin);
                let min_x = pin.x_units.min(root_x_units);
                let max_x = pin.x_units.max(root_x_units);
                let min_y = pin.y_units.min(root_y_units);
                let max_y = pin.y_units.max(root_y_units);
                parts[part_index].bounds.update_x(min_x, max_x);
                parts[part_index].bounds.update_y(min_y, max_y);
                parts[part_index].pins.push(pin);
                global_bounds.update_x(min_x, max_x);
                global_bounds.update_y(min_y, max_y);
            }
            "RECT" => {
                let part_index = ensure_current_part_index(&mut parts, &mut current_part_index);
                let owner_part_id = parts[part_index].owner_part_id;
                let rect = RectRaw {
                    x1_units: common::row_f64(row, 2, 0.0),
                    y1_units: common::row_f64(row, 3, 0.0),
                    x2_units: common::row_f64(row, 4, 0.0),
                    y2_units: common::row_f64(row, 5, 0.0),
                    owner_part_id,
                };
                let min_x = rect.x1_units.min(rect.x2_units);
                let max_x = rect.x1_units.max(rect.x2_units);
                let min_y = rect.y1_units.min(rect.y2_units);
                let max_y = rect.y1_units.max(rect.y2_units);
                parts[part_index].bounds.update_x(min_x, max_x);
                parts[part_index].bounds.update_y(min_y, max_y);
                parts[part_index].rectangles.push(rect);
                global_bounds.update_x(min_x, max_x);
                global_bounds.update_y(min_y, max_y);
            }
            "POLY" | "POLYGON" | "PATH" => {
                let Some(shape) = row.get(2) else {
                    continue;
                };
                let points = parse_path_raw_points(shape);
                if points.len() < 2 {
                    continue;
                }
                let part_index = ensure_current_part_index(&mut parts, &mut current_part_index);
                let owner_part_id = parts[part_index].owner_part_id;
                for point in &points {
                    parts[part_index]
                        .bounds
                        .update_x(point.x_units, point.x_units);
                    parts[part_index]
                        .bounds
                        .update_y(point.y_units, point.y_units);
                    global_bounds.update_x(point.x_units, point.x_units);
                    global_bounds.update_y(point.y_units, point.y_units);
                }
                parts[part_index].polylines.push(PolylineRaw {
                    points,
                    owner_part_id,
                });
            }
            "LINE" => {
                let points = vec![
                    PointUnits {
                        x_units: common::row_f64(row, 2, 0.0),
                        y_units: common::row_f64(row, 3, 0.0),
                    },
                    PointUnits {
                        x_units: common::row_f64(row, 4, 0.0),
                        y_units: common::row_f64(row, 5, 0.0),
                    },
                ];
                let part_index = ensure_current_part_index(&mut parts, &mut current_part_index);
                let owner_part_id = parts[part_index].owner_part_id;
                for point in &points {
                    parts[part_index]
                        .bounds
                        .update_x(point.x_units, point.x_units);
                    parts[part_index]
                        .bounds
                        .update_y(point.y_units, point.y_units);
                    global_bounds.update_x(point.x_units, point.x_units);
                    global_bounds.update_y(point.y_units, point.y_units);
                }
                parts[part_index].polylines.push(PolylineRaw {
                    points,
                    owner_part_id,
                });
            }
            "ARC" => {
                let part_index = ensure_current_part_index(&mut parts, &mut current_part_index);
                let owner_part_id = parts[part_index].owner_part_id;
                let arc = ArcRaw {
                    start: PointUnits {
                        x_units: common::row_f64(row, 2, 0.0),
                        y_units: common::row_f64(row, 3, 0.0),
                    },
                    mid: PointUnits {
                        x_units: common::row_f64(row, 4, 0.0),
                        y_units: common::row_f64(row, 5, 0.0),
                    },
                    end: PointUnits {
                        x_units: common::row_f64(row, 6, 0.0),
                        y_units: common::row_f64(row, 7, 0.0),
                    },
                    owner_part_id,
                };
                for point in [arc.start, arc.mid, arc.end] {
                    parts[part_index]
                        .bounds
                        .update_x(point.x_units, point.x_units);
                    parts[part_index]
                        .bounds
                        .update_y(point.y_units, point.y_units);
                    global_bounds.update_x(point.x_units, point.x_units);
                    global_bounds.update_y(point.y_units, point.y_units);
                }
                parts[part_index].arcs.push(arc);
            }
            "CIRCLE" => {
                let r = common::row_f64(row, 4, 0.0).abs();
                if r <= 0.000001 {
                    continue;
                }
                let part_index = ensure_current_part_index(&mut parts, &mut current_part_index);
                let owner_part_id = parts[part_index].owner_part_id;
                let filled = r <= 1.0 + f64::EPSILON;
                let ellipse = EllipseRaw {
                    center_x_units: common::row_f64(row, 2, 0.0),
                    center_y_units: common::row_f64(row, 3, 0.0),
                    radius_x_units: r,
                    radius_y_units: r,
                    owner_part_id,
                    is_filled: filled,
                    is_transparent: !filled,
                };
                update_ellipse_bounds(&mut parts[part_index].bounds, &ellipse);
                update_ellipse_bounds(&mut global_bounds, &ellipse);
                parts[part_index].ellipses.push(ellipse);
            }
            "ELLIPSE" => {
                let rx = common::row_f64(row, 4, 0.0).abs();
                let ry = common::row_f64(row, 5, 0.0).abs();
                if rx <= 0.000001 || ry <= 0.000001 {
                    continue;
                }
                let part_index = ensure_current_part_index(&mut parts, &mut current_part_index);
                let owner_part_id = parts[part_index].owner_part_id;
                let filled = rx.max(ry) <= 1.0 + f64::EPSILON;
                let ellipse = EllipseRaw {
                    center_x_units: common::row_f64(row, 2, 0.0),
                    center_y_units: common::row_f64(row, 3, 0.0),
                    radius_x_units: rx,
                    radius_y_units: ry,
                    owner_part_id,
                    is_filled: filled,
                    is_transparent: !filled,
                };
                update_ellipse_bounds(&mut parts[part_index].bounds, &ellipse);
                update_ellipse_bounds(&mut global_bounds, &ellipse);
                parts[part_index].ellipses.push(ellipse);
            }
            "TEXT" => {
                let text = normalize_text_value(&common::row_string(row, 5));
                if text.is_empty() {
                    continue;
                }
                let part_index = ensure_current_part_index(&mut parts, &mut current_part_index);
                let owner_part_id = parts[part_index].owner_part_id;
                let label = TextRaw {
                    text,
                    x_units: common::row_f64(row, 2, 0.0),
                    y_units: common::row_f64(row, 3, 0.0),
                    rotation_degrees: common::row_f64(row, 4, 0.0),
                    owner_part_id,
                };
                update_text_bounds(&mut parts[part_index].bounds, &label);
                update_text_bounds(&mut global_bounds, &label);
                parts[part_index].labels.push(label);
            }
            _ => {}
        }
    }

    if parts.is_empty() {
        parts.push(PartRaw::new(1, None));
    }
    let description = metadata
        .description
        .clone()
        .filter(|value| !value.trim().is_empty())
        .or_else(|| nested_string(payload, &["result", "description"]))
        .filter(|value| !value.trim().is_empty())
        .unwrap_or_else(|| "Generated from EasyEDA symbol".to_string());
    let designator_text = metadata
        .designator
        .clone()
        .filter(|value| !value.trim().is_empty())
        .or_else(|| root_attrs.get("DESIGNATOR").cloned())
        .filter(|value| !value.trim().is_empty())
        .unwrap_or_else(|| "*".to_string());
    let comment_text = metadata
        .comment
        .clone()
        .filter(|value| !value.trim().is_empty())
        .or_else(|| root_attrs.get("NAME").cloned())
        .filter(|value| !value.trim().is_empty())
        .unwrap_or_else(|| {
            let fallback = component_name.trim();
            if fallback.is_empty() { "*" } else { fallback }.to_string()
        });
    let parameters = metadata
        .parameters
        .iter()
        .filter(|parameter| !parameter.name.trim().is_empty() && !parameter.value.trim().is_empty())
        .cloned()
        .collect();
    let symbol_bounds = global_bounds.finish();
    let designator_location = if parts.len() > 1 {
        multipart_designator_location_for_bounds(symbol_bounds)
    } else {
        symbol_bounds
            .map(|bounds| {
                common::CoordPoint::from_symbol_units(
                    bounds.min_x_units,
                    bounds.max_y_units + DESIGNATOR_MARGIN_UNITS,
                )
            })
            .unwrap_or_else(|| common::CoordPoint::from_symbol_units(0.0, DESIGNATOR_MARGIN_UNITS))
    };
    let comment_location = if parts.len() > 1 {
        multipart_comment_location_above_designator(symbol_bounds)
    } else {
        comment_location_for_bounds(symbol_bounds, &comment_text)
    };
    let mut component = Component {
        name: normalize_component_name(component_name),
        description,
        designator_text,
        show_designator: metadata.show_designator.unwrap_or(true),
        designator_location,
        comment_text,
        show_comment: metadata.show_comment.unwrap_or(false),
        comment_location,
        parameters,
        implementations: Vec::new(),
        part_count: parts.len().max(1),
        pins: Vec::new(),
        rectangles: Vec::new(),
        polylines: Vec::new(),
        arcs: Vec::new(),
        ellipses: Vec::new(),
        labels: Vec::new(),
    };
    let mut has_any_body = false;
    for part in &parts {
        // SchLib stores one component-level Designator for every part. Align
        // every multipart body to the common top-left corner so that native
        // designator stays immediately above A, B, ... even when their source
        // heights differ. All graphics and pins receive the same translation.
        let (part_offset_x_units, part_offset_y_units) = if parts.len() > 1 {
            match (symbol_bounds, part.bounds.finish()) {
                (Some(target), Some(bounds)) => (
                    target.min_x_units - bounds.min_x_units,
                    target.max_y_units - bounds.max_y_units,
                ),
                _ => (0.0, 0.0),
            }
        } else {
            (0.0, 0.0)
        };
        let complex = part.has_complex_body();
        if !part.rectangles.is_empty() {
            for rect in &part.rectangles {
                component.rectangles.push(Rectangle {
                    corner1: common::CoordPoint::from_symbol_units(
                        rect.x1_units + part_offset_x_units,
                        rect.y1_units + part_offset_y_units,
                    ),
                    corner2: common::CoordPoint::from_symbol_units(
                        rect.x2_units + part_offset_x_units,
                        rect.y2_units + part_offset_y_units,
                    ),
                    color_bgr: common::BORDER_BGR,
                    fill_color_bgr: if complex { WHITE_BGR } else { common::FILL_BGR },
                    is_filled: !complex,
                    is_transparent: complex,
                    line_width_index: BODY_LINE_WIDTH_INDEX,
                    owner_part_id: rect.owner_part_id,
                });
                has_any_body = true;
            }
        } else if let Some(bounds) = part.bounds.finish() {
            if !part.pins.is_empty() && !part.has_graphics() {
                component.rectangles.push(Rectangle {
                    corner1: common::CoordPoint::from_symbol_units(
                        bounds.min_x_units + part_offset_x_units,
                        bounds.min_y_units + part_offset_y_units,
                    ),
                    corner2: common::CoordPoint::from_symbol_units(
                        bounds.max_x_units + part_offset_x_units,
                        bounds.max_y_units + part_offset_y_units,
                    ),
                    color_bgr: common::BORDER_BGR,
                    fill_color_bgr: if complex { WHITE_BGR } else { common::FILL_BGR },
                    is_filled: !complex,
                    is_transparent: complex,
                    line_width_index: BODY_LINE_WIDTH_INDEX,
                    owner_part_id: part.owner_part_id,
                });
                has_any_body = true;
            }
        }
        for polyline in &part.polylines {
            component.polylines.push(Polyline {
                points: polyline
                    .points
                    .iter()
                    .map(|point| {
                        common::CoordPoint::from_symbol_units(
                            point.x_units + part_offset_x_units,
                            point.y_units + part_offset_y_units,
                        )
                    })
                    .collect(),
                color_bgr: common::SYMBOL_BGR,
                line_width_index: GRAPHIC_LINE_WIDTH_INDEX,
                owner_part_id: polyline.owner_part_id,
            });
            has_any_body = true;
        }
        for arc in &part.arcs {
            if let Some(mut converted) = arc_from_raw(arc) {
                converted.center.x_raw += common::raw_from_symbol_units(part_offset_x_units);
                converted.center.y_raw += common::raw_from_symbol_units(part_offset_y_units);
                component.arcs.push(converted);
            } else {
                component.polylines.push(Polyline {
                    points: vec![
                        common::CoordPoint::from_symbol_units(
                            arc.start.x_units + part_offset_x_units,
                            arc.start.y_units + part_offset_y_units,
                        ),
                        common::CoordPoint::from_symbol_units(
                            arc.mid.x_units + part_offset_x_units,
                            arc.mid.y_units + part_offset_y_units,
                        ),
                        common::CoordPoint::from_symbol_units(
                            arc.end.x_units + part_offset_x_units,
                            arc.end.y_units + part_offset_y_units,
                        ),
                    ],
                    color_bgr: common::SYMBOL_BGR,
                    line_width_index: GRAPHIC_LINE_WIDTH_INDEX,
                    owner_part_id: arc.owner_part_id,
                });
            }
            has_any_body = true;
        }
        for ellipse in &part.ellipses {
            component.ellipses.push(Ellipse {
                center: common::CoordPoint::from_symbol_units(
                    ellipse.center_x_units + part_offset_x_units,
                    ellipse.center_y_units + part_offset_y_units,
                ),
                radius_x_raw: common::raw_from_symbol_units(ellipse.radius_x_units),
                radius_y_raw: common::raw_from_symbol_units(ellipse.radius_y_units),
                color_bgr: common::SYMBOL_BGR,
                fill_color_bgr: if ellipse.is_filled {
                    common::SYMBOL_BGR
                } else {
                    WHITE_BGR
                },
                is_filled: ellipse.is_filled,
                is_transparent: ellipse.is_transparent,
                line_width_index: GRAPHIC_LINE_WIDTH_INDEX,
                owner_part_id: ellipse.owner_part_id,
            });
            has_any_body = true;
        }
        for label in &part.labels {
            component.labels.push(Label {
                text: label.text.clone(),
                location: common::CoordPoint::from_symbol_units(
                    label.x_units + part_offset_x_units,
                    label.y_units + part_offset_y_units,
                ),
                orientation: text_orientation_from_rotation(label.rotation_degrees),
                color_bgr: common::SYMBOL_BGR,
                owner_part_id: label.owner_part_id,
            });
            has_any_body = true;
        }
        for (pin_index, pin) in part.pins.iter().enumerate() {
            let attrs = attr_by_parent.get(&pin.id);
            let designator = common::safe_attr(attrs, "NUMBER")
                .map(ToOwned::to_owned)
                .unwrap_or_else(|| (pin_index + 1).to_string());
            let name = common::safe_attr(attrs, "NAME")
                .map(normalize_pin_name)
                .unwrap_or_else(|| designator.clone());
            let source_length_units = if pin.length_units > 0.000001 {
                pin.length_units
            } else {
                10.0
            };
            let export_length_units = source_length_units;
            // Preserve EasyEDA's explicit canvas visibility. The values remain
            // stored on the Altium pin even when their labels are hidden.
            let show_name = common::safe_attr_flag(attrs, "NAME", !name.trim().is_empty());
            let show_designator =
                common::safe_attr_flag(attrs, "NUMBER", !designator.trim().is_empty());
            let (root_x_units, root_y_units) = pin_root_from_easyeda(pin);
            let location = common::CoordPoint::from_symbol_units(
                root_x_units + part_offset_x_units,
                root_y_units + part_offset_y_units,
            );
            let orientation = pin_orientation_from_easyeda_rotation(pin.rotation_degrees);
            let electrical_type = pin_electrical_type_from_attrs(attrs);
            component.pins.push(Pin {
                designator,
                name: name.clone(),
                location,
                length_raw: common::raw_from_symbol_units(export_length_units),
                orientation,
                electrical_type,
                show_name,
                show_designator,
                color_bgr: common::SYMBOL_BGR,
                owner_part_id: pin.owner_part_id,
                owner_part_display_mode: 0,
            });
        }
    }

    // Some two-terminal sources (e.g. C76939) mark the terminals IN.
    // Never coerce an input paired with a real output, bidirectional or power
    // pin; also count the whole device rather than each unit separately.
    if component.part_count == 1
        && component.pins.len() == 2
        && component.pins.iter().all(|p| matches!(p.electrical_type, 0 | PIN_ELECTRICAL_PASSIVE))
    {
        for pin in &mut component.pins {
            pin.electrical_type = PIN_ELECTRICAL_PASSIVE;
        }
    }

    let is_two_pin_passive =
        is_two_pin_passive_designator(&component.designator_text) && component.pins.len() == 2;
    if is_two_pin_passive {
        for pin in &mut component.pins {
            pin.show_designator = false;
            if pin.name.trim() == pin.designator.trim() {
                pin.show_name = false;
            }
        }
    }

    // Explicit CRDITO visibility already accounts for part type, polarity and
    // manual overrides. Leave the legacy defaults above for unconfigured CLI use.
    if let Some(show_pin_names) = metadata.show_pin_names {
        for pin in &mut component.pins {
            pin.show_name = show_pin_names;
        }
    }
    if let Some(show_pin_designators) = metadata.show_pin_designators {
        for pin in &mut component.pins {
            pin.show_designator = show_pin_designators;
        }
    }

    if !has_any_body {
        if let Some(bounds) = symbol_bounds {
            component.rectangles.push(Rectangle {
                corner1: common::CoordPoint::from_symbol_units(
                    bounds.min_x_units,
                    bounds.min_y_units,
                ),
                corner2: common::CoordPoint::from_symbol_units(
                    bounds.max_x_units,
                    bounds.max_y_units,
                ),
                color_bgr: common::BORDER_BGR,
                fill_color_bgr: WHITE_BGR,
                is_filled: false,
                is_transparent: true,
                line_width_index: BODY_LINE_WIDTH_INDEX,
                owner_part_id: 1,
            });
        }
    }

    add_metadata_implementation(&mut component, metadata);
    Ok(component)
}

fn is_two_pin_passive_designator(designator: &str) -> bool {
    let normalized = designator.trim().to_ascii_uppercase();
    let Some(prefix) = normalized.chars().next() else {
        return false;
    };
    if !matches!(prefix, 'R' | 'C' | 'L') {
        return false;
    }

    normalized[1..]
        .chars()
        .all(|character| character == '?' || character.is_ascii_digit())
}

fn add_metadata_implementation(component: &mut Component, metadata: &SchlibMetadata) {
    let Some(model_name) = metadata
        .footprint_model_name
        .as_deref()
        .map(str::trim)
        .filter(|value| !value.is_empty())
    else {
        return;
    };

    let data_file_entities = metadata
        .footprint_library_file
        .as_deref()
        .map(str::trim)
        .filter(|value| !value.is_empty())
        .map(|value| vec![value.to_string()])
        .unwrap_or_default();

    let mut seen_designators = HashSet::new();
    let mut map_definers = Vec::new();
    for pin in &component.pins {
        let designator = pin.designator.trim();
        if designator.is_empty() || !seen_designators.insert(designator.to_ascii_lowercase()) {
            continue;
        }
        map_definers.push(MapDefiner {
            designator_interface: designator.to_string(),
            designator_implementations: vec![designator.to_string()],
            is_trivial: true,
        });
    }

    component.implementations.push(Implementation {
        description: Some("PCB footprint".to_string()),
        model_name: model_name.to_string(),
        model_type: "PCBLIB".to_string(),
        is_current: true,
        data_file_kinds: vec!["PCBLib".to_string()],
        data_file_entities,
        map_definers,
    });
}

fn update_ellipse_bounds(bounds: &mut common::OptionalBounds, ellipse: &EllipseRaw) {
    bounds.update_x(
        ellipse.center_x_units - ellipse.radius_x_units,
        ellipse.center_x_units + ellipse.radius_x_units,
    );
    bounds.update_y(
        ellipse.center_y_units - ellipse.radius_y_units,
        ellipse.center_y_units + ellipse.radius_y_units,
    );
}

fn update_text_bounds(bounds: &mut common::OptionalBounds, label: &TextRaw) {
    let (width_units, height_units) = text_dimensions_units(&label.text);
    let normalized_rotation = label.rotation_degrees.rem_euclid(360.0);
    let is_vertical = (45.0..135.0).contains(&normalized_rotation)
        || (225.0..315.0).contains(&normalized_rotation);
    let (width_units, height_units) = if is_vertical {
        (height_units, width_units)
    } else {
        (width_units, height_units)
    };

    // EasyEDA text anchor conventions vary by primitive. Reserve the full
    // estimated extent on either side of the anchor so metadata placed outside
    // this bound cannot overlap an existing symbol label.
    bounds.update_x(
        label.x_units - width_units - TEXT_BOUNDS_PADDING_UNITS,
        label.x_units + width_units + TEXT_BOUNDS_PADDING_UNITS,
    );
    bounds.update_y(
        label.y_units - height_units - TEXT_BOUNDS_PADDING_UNITS,
        label.y_units + height_units + TEXT_BOUNDS_PADDING_UNITS,
    );
}

fn text_dimensions_units(text: &str) -> (f64, f64) {
    let line_count = text.lines().count().max(1) as f64;
    let widest_line_units = text
        .lines()
        .map(|line| {
            line.chars()
                .map(|character| {
                    if character.is_ascii() {
                        DEFAULT_TEXT_WIDTH_UNITS
                    } else {
                        WIDE_TEXT_WIDTH_UNITS
                    }
                })
                .sum::<f64>()
        })
        .fold(0.0, f64::max)
        .max(DEFAULT_TEXT_WIDTH_UNITS);

    (widest_line_units, line_count * DEFAULT_TEXT_HEIGHT_UNITS)
}

fn comment_location_for_bounds(
    symbol_bounds: Option<common::Bounds>,
    comment_text: &str,
) -> common::CoordPoint {
    let (_, comment_height_units) = text_dimensions_units(comment_text);
    symbol_bounds
        .map(|bounds| {
            common::CoordPoint::from_symbol_units(
                bounds.min_x_units,
                bounds.min_y_units - comment_height_units - COMMENT_MARGIN_UNITS,
            )
        })
        .unwrap_or_else(|| {
            common::CoordPoint::from_symbol_units(0.0, -comment_height_units - COMMENT_MARGIN_UNITS)
        })
}

fn multipart_designator_location_for_bounds(
    symbol_bounds: Option<common::Bounds>,
) -> common::CoordPoint {
    symbol_bounds
        .map(|bounds| {
            common::CoordPoint::from_symbol_units(
                bounds.min_x_units,
                bounds.max_y_units + DESIGNATOR_MARGIN_UNITS,
            )
        })
        .unwrap_or_else(|| common::CoordPoint::from_symbol_units(0.0, DESIGNATOR_MARGIN_UNITS))
}

fn multipart_comment_location_above_designator(
    symbol_bounds: Option<common::Bounds>,
) -> common::CoordPoint {
    let offset_units = DESIGNATOR_MARGIN_UNITS + DEFAULT_TEXT_HEIGHT_UNITS + COMMENT_MARGIN_UNITS;
    symbol_bounds
        .map(|bounds| {
            common::CoordPoint::from_symbol_units(
                bounds.min_x_units,
                bounds.max_y_units + offset_units,
            )
        })
        .unwrap_or_else(|| common::CoordPoint::from_symbol_units(0.0, offset_units))
}

fn normalize_text_value(text: &str) -> String {
    text.split_whitespace().collect::<Vec<_>>().join(" ")
}
fn ensure_current_part_index(parts: &mut Vec<PartRaw>, current: &mut Option<usize>) -> usize {
    if current.is_none() {
        parts.push(PartRaw::new(1, None));
        *current = Some(0);
    }
    current.expect("part index")
}

fn parse_path_raw_points(shape: &Value) -> Vec<PointUnits> {
    match shape {
        Value::Array(values) => parse_path_array_points(values),
        Value::String(text) => parse_svg_path_points(text),
        _ => Vec::new(),
    }
}

fn parse_path_array_points(values: &[Value]) -> Vec<PointUnits> {
    let mut points = Vec::new();
    let mut index = 0usize;
    let mut start = None;
    let mut current = None;
    while index < values.len() {
        match &values[index] {
            Value::String(command) => {
                let cmd = command.trim().to_ascii_uppercase();
                index += 1;
                match cmd.as_str() {
                    "Z" | "CLOSE" => {
                        if let (Some(first), Some(last)) = (start, current) {
                            if !same_point(first, last) {
                                add_path_point(&mut points, first.x_units, first.y_units);
                                current = Some(first);
                            }
                        }
                    }
                    "M" | "L" => {
                        while index + 1 < values.len() {
                            let Some(x) = values.get(index).and_then(common::value_as_f64) else {
                                break;
                            };
                            let Some(y) = values.get(index + 1).and_then(common::value_as_f64)
                            else {
                                break;
                            };
                            add_path_point(&mut points, x, y);
                            current = Some(PointUnits {
                                x_units: x,
                                y_units: y,
                            });
                            if start.is_none() {
                                start = current;
                            }
                            index += 2;
                        }
                    }
                    "H" => {
                        while index < values.len() {
                            let Some(x) = values.get(index).and_then(common::value_as_f64) else {
                                break;
                            };
                            let y = current.map_or(0.0, |point| point.y_units);
                            add_path_point(&mut points, x, y);
                            current = Some(PointUnits {
                                x_units: x,
                                y_units: y,
                            });
                            if start.is_none() {
                                start = current;
                            }
                            index += 1;
                        }
                    }
                    "V" => {
                        while index < values.len() {
                            let Some(y) = values.get(index).and_then(common::value_as_f64) else {
                                break;
                            };
                            let x = current.map_or(0.0, |point| point.x_units);
                            add_path_point(&mut points, x, y);
                            current = Some(PointUnits {
                                x_units: x,
                                y_units: y,
                            });
                            if start.is_none() {
                                start = current;
                            }
                            index += 1;
                        }
                    }
                    "ARC" | "A" => {
                        if index + 2 < values.len() {
                            if let (Some(x), Some(y)) = (
                                values.get(index + 1).and_then(common::value_as_f64),
                                values.get(index + 2).and_then(common::value_as_f64),
                            ) {
                                add_path_point(&mut points, x, y);
                                current = Some(PointUnits {
                                    x_units: x,
                                    y_units: y,
                                });
                                if start.is_none() {
                                    start = current;
                                }
                                index += 3;
                            }
                        }
                    }
                    _ => {}
                }
            }
            _ => {
                if index + 1 < values.len() {
                    if let (Some(x), Some(y)) = (
                        values.get(index).and_then(common::value_as_f64),
                        values.get(index + 1).and_then(common::value_as_f64),
                    ) {
                        add_path_point(&mut points, x, y);
                        current = Some(PointUnits {
                            x_units: x,
                            y_units: y,
                        });
                        if start.is_none() {
                            start = current;
                        }
                        index += 2;
                        continue;
                    }
                }
                index += 1;
            }
        }
    }
    points
}
fn parse_svg_path_points(text: &str) -> Vec<PointUnits> {
    let tokens = tokenize_svg_path(text);
    let mut points = Vec::new();
    let mut index = 0usize;
    let mut command = 'M';
    let mut current = PointUnits {
        x_units: 0.0,
        y_units: 0.0,
    };
    let mut start = None;
    while index < tokens.len() {
        if let Some(letter) = tokens[index]
            .chars()
            .next()
            .filter(|ch| tokens[index].len() == 1 && ch.is_ascii_alphabetic())
        {
            command = letter;
            index += 1;
            if matches!(command, 'Z' | 'z') {
                if let Some(first) = start {
                    if !same_point(first, current) {
                        add_path_point(&mut points, first.x_units, first.y_units);
                        current = first;
                    }
                }
                continue;
            }
        }
        match command {
            'M' | 'm' => {
                if index + 1 >= tokens.len() {
                    break;
                }
                let Some(mut x) = tokens[index].parse::<f64>().ok() else {
                    break;
                };
                let Some(mut y) = tokens[index + 1].parse::<f64>().ok() else {
                    break;
                };
                if command == 'm' {
                    x += current.x_units;
                    y += current.y_units;
                }
                add_path_point(&mut points, x, y);
                current = PointUnits {
                    x_units: x,
                    y_units: y,
                };
                if start.is_none() {
                    start = Some(current);
                }
                command = if command == 'm' { 'l' } else { 'L' };
                index += 2;
            }
            'L' | 'l' => {
                if index + 1 >= tokens.len() {
                    break;
                }
                let Some(mut x) = tokens[index].parse::<f64>().ok() else {
                    break;
                };
                let Some(mut y) = tokens[index + 1].parse::<f64>().ok() else {
                    break;
                };
                if command == 'l' {
                    x += current.x_units;
                    y += current.y_units;
                }
                add_path_point(&mut points, x, y);
                current = PointUnits {
                    x_units: x,
                    y_units: y,
                };
                if start.is_none() {
                    start = Some(current);
                }
                index += 2;
            }
            'H' | 'h' => {
                let Some(mut x) = tokens
                    .get(index)
                    .and_then(|token| token.parse::<f64>().ok())
                else {
                    break;
                };
                if command == 'h' {
                    x += current.x_units;
                }
                add_path_point(&mut points, x, current.y_units);
                current = PointUnits {
                    x_units: x,
                    y_units: current.y_units,
                };
                if start.is_none() {
                    start = Some(current);
                }
                index += 1;
            }
            'V' | 'v' => {
                let Some(mut y) = tokens
                    .get(index)
                    .and_then(|token| token.parse::<f64>().ok())
                else {
                    break;
                };
                if command == 'v' {
                    y += current.y_units;
                }
                add_path_point(&mut points, current.x_units, y);
                current = PointUnits {
                    x_units: current.x_units,
                    y_units: y,
                };
                if start.is_none() {
                    start = Some(current);
                }
                index += 1;
            }
            'A' | 'a' => {
                if index + 6 >= tokens.len() {
                    break;
                }
                let Some(mut x) = tokens[index + 5].parse::<f64>().ok() else {
                    break;
                };
                let Some(mut y) = tokens[index + 6].parse::<f64>().ok() else {
                    break;
                };
                if command == 'a' {
                    x += current.x_units;
                    y += current.y_units;
                }
                add_path_point(&mut points, x, y);
                current = PointUnits {
                    x_units: x,
                    y_units: y,
                };
                if start.is_none() {
                    start = Some(current);
                }
                index += 7;
            }
            'C' | 'c' => {
                if index + 5 >= tokens.len() {
                    break;
                }
                let Some(mut x) = tokens[index + 4].parse::<f64>().ok() else {
                    break;
                };
                let Some(mut y) = tokens[index + 5].parse::<f64>().ok() else {
                    break;
                };
                if command == 'c' {
                    x += current.x_units;
                    y += current.y_units;
                }
                add_path_point(&mut points, x, y);
                current = PointUnits {
                    x_units: x,
                    y_units: y,
                };
                if start.is_none() {
                    start = Some(current);
                }
                index += 6;
            }
            'Q' | 'q' | 'S' | 's' => {
                if index + 3 >= tokens.len() {
                    break;
                }
                let Some(mut x) = tokens[index + 2].parse::<f64>().ok() else {
                    break;
                };
                let Some(mut y) = tokens[index + 3].parse::<f64>().ok() else {
                    break;
                };
                if command.is_ascii_lowercase() {
                    x += current.x_units;
                    y += current.y_units;
                }
                add_path_point(&mut points, x, y);
                current = PointUnits {
                    x_units: x,
                    y_units: y,
                };
                if start.is_none() {
                    start = Some(current);
                }
                index += 4;
            }
            _ => index += 1,
        }
    }
    points
}

fn tokenize_svg_path(text: &str) -> Vec<String> {
    let mut tokens = Vec::new();
    let mut current = String::new();
    let mut chars = text.chars().peekable();
    while let Some(ch) = chars.next() {
        if ch.is_ascii_alphabetic() {
            if !current.trim().is_empty() {
                tokens.push(current.trim().to_string());
                current.clear();
            }
            tokens.push(ch.to_string());
            continue;
        }
        if ch == ',' || ch.is_whitespace() {
            if !current.trim().is_empty() {
                tokens.push(current.trim().to_string());
                current.clear();
            }
            continue;
        }
        if (ch == '-' || ch == '+') && !current.is_empty() && current != "e" && current != "E" {
            if !current.trim().is_empty() {
                tokens.push(current.trim().to_string());
                current.clear();
            }
        }
        current.push(ch);
        if matches!(chars.peek(), Some(next) if next.is_ascii_alphabetic() || *next == ',' || next.is_whitespace())
        {
            if !current.trim().is_empty() {
                tokens.push(current.trim().to_string());
                current.clear();
            }
        }
    }
    if !current.trim().is_empty() {
        tokens.push(current.trim().to_string());
    }
    tokens
}

fn add_path_point(points: &mut Vec<PointUnits>, x_units: f64, y_units: f64) {
    let point = PointUnits { x_units, y_units };
    if points
        .last()
        .copied()
        .is_some_and(|last| same_point(last, point))
    {
        return;
    }
    points.push(point);
}
fn same_point(left: PointUnits, right: PointUnits) -> bool {
    (left.x_units - right.x_units).abs() < 1e-9 && (left.y_units - right.y_units).abs() < 1e-9
}

pub fn write_schlib(component: &Component, output_path: &Path) -> Result<()> {
    write_schlib_library(std::slice::from_ref(component), output_path)
}

pub fn write_schlib_library(components: &[Component], output_path: &Path) -> Result<()> {
    if components.is_empty() {
        return Err(crate::error::AppError::Other(
            "cannot write empty SchLib library".to_string(),
        ));
    }

    let sections = collect_sections(components);
    let file = File::create(output_path)?;
    let mut compound = cfb::CompoundFile::create(file)?;

    write_stream(&mut compound, "/FileHeader", &file_header_bytes(components))?;
    let section_keys = collect_section_key_pairs(&sections);
    if !section_keys.is_empty() {
        write_stream(
            &mut compound,
            "/SectionKeys",
            &section_keys_bytes(&section_keys),
        )?;
    }
    for (component, section_key) in &sections {
        compound.create_storage(&format!("/{section_key}/"))?;
        write_stream(
            &mut compound,
            &format!("/{section_key}/Data"),
            &component_data_bytes(component),
        )?;
        if let Some(pin_wide_text) = pin_wide_text_bytes(component) {
            write_stream(
                &mut compound,
                &format!("/{section_key}/PinWideText"),
                &pin_wide_text,
            )?;
        }
    }
    write_stream(&mut compound, "/Storage", &storage_bytes())?;
    compound.flush()?;
    Ok(())
}

fn collect_sections<'a>(components: &'a [Component]) -> Vec<(&'a Component, String)> {
    let mut used = HashSet::new();
    components
        .iter()
        .map(|component| {
            let section_key = unique_section_key(&component.name, &mut used);
            (component, section_key)
        })
        .collect()
}

fn collect_section_key_pairs(sections: &[(&Component, String)]) -> Vec<(String, String)> {
    sections
        .iter()
        .filter_map(|(component, section_key)| {
            (section_key.as_str() != component.name.as_str())
                .then(|| (component.name.clone(), section_key.clone()))
        })
        .collect()
}

fn unique_section_key(name: &str, used: &mut HashSet<String>) -> String {
    let base = common::section_key_from_name(name);
    if used.insert(base.clone()) {
        return base;
    }

    let mut index = 2usize;
    loop {
        let suffix = format!("_{index}");
        let max_len = 31usize.saturating_sub(suffix.len());
        let prefix: String = base.chars().take(max_len.max(1)).collect();
        let candidate = format!("{prefix}{suffix}");
        if used.insert(candidate.clone()) {
            return candidate;
        }
        index += 1;
    }
}

fn write_stream(
    compound: &mut cfb::CompoundFile<File>,
    stream_path: &str,
    data: &[u8],
) -> std::io::Result<()> {
    let mut stream = compound.create_stream(stream_path)?;
    stream.write_all(data)
}

fn file_header_bytes(components: &[Component]) -> Vec<u8> {
    let mut writer = common::BinaryWriter::default();
    let mut params = common::Params::default();
    params.push(
        "HEADER",
        "Protel for Windows - Schematic Library Editor Binary File Version 5.0",
    );
    params.push("WEIGHT", schlib_weight(components).to_string());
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
    params.push("COMPCOUNT", components.len().to_string());
    for (index, component) in components.iter().enumerate() {
        params.push(format!("LIBREF{index}"), &component.name);
        params.push(format!("COMPDESCR{index}"), &component.description);
        params.push(
            format!("PARTCOUNT{index}"),
            (component.part_count + 1).to_string(),
        );
    }
    writer.write_cstring_param_block(&params);
    writer.write_i32(components.len() as i32);
    for component in components {
        writer.write_string_block(&component.name);
    }
    writer.into_inner()
}

fn section_keys_bytes(section_keys: &[(String, String)]) -> Vec<u8> {
    let mut writer = common::BinaryWriter::default();
    let mut params = common::Params::default();
    params.push("KeyCount", section_keys.len().to_string());
    for (index, (component_name, section_key)) in section_keys.iter().enumerate() {
        params.push(format!("LibRef{index}"), component_name);
        params.push(format!("SectionKey{index}"), section_key);
    }
    writer.write_cstring_param_block(&params);
    writer.into_inner()
}
fn storage_bytes() -> Vec<u8> {
    let mut writer = common::BinaryWriter::default();
    let mut params = common::Params::default();
    params.push("HEADER", "Icon storage");
    writer.write_cstring_param_block(&params);
    writer.into_inner()
}

fn pin_wide_text_bytes(component: &Component) -> Option<Vec<u8>> {
    let entries = component
        .pins
        .iter()
        .enumerate()
        .filter_map(|(index, pin)| {
            let mut values = Vec::new();
            if pin_field_needs_wide_text(&pin.name) {
                values.push(("NAME", pin.name.as_str()));
            }
            if pin_field_needs_wide_text(&pin.designator) {
                values.push(("DESIG", pin.designator.as_str()));
            }
            (!values.is_empty()).then_some((index, values))
        })
        .collect::<Vec<_>>();
    if entries.is_empty() {
        return None;
    }

    let mut writer = common::BinaryWriter::default();
    let mut header = common::Params::default();
    header.push("HEADER", "PinWideText");
    header.push("WEIGHT", entries.len().to_string());
    writer.write_cstring_param_block(&header);

    for (index, values) in entries {
        let mut text = String::new();
        for (key, value) in values {
            text.push('|');
            text.push_str(key);
            text.push('=');
            text.push_str(&value.replace('|', "¦"));
        }
        let utf16 = text
            .encode_utf16()
            .flat_map(u16::to_le_bytes)
            .collect::<Vec<_>>();
        let mut inner = Vec::with_capacity(4 + utf16.len());
        inner.extend_from_slice(&(utf16.len() as i32).to_le_bytes());
        inner.extend_from_slice(&utf16);
        let compressed = zlib_store(&inner);

        writer.write_block(0x01, |entry| {
            entry.write_u8(0xD0);
            entry.write_pascal_short_string(&index.to_string());
            entry.write_i32(compressed.len() as i32);
            entry.write_bytes(&compressed);
        });
    }
    Some(writer.into_inner())
}

fn pin_field_needs_wide_text(value: &str) -> bool {
    value.len() > 254
        || value
            .chars()
            .any(|character| character as u32 > 0x7E && character != '\u{008E}')
}
fn schlib_weight(components: &[Component]) -> usize {
    components.iter().map(component_weight).sum()
}

fn component_weight(component: &Component) -> usize {
    1 + component.rectangles.len()
        + component.labels.len()
        + component.polylines.len()
        + component.arcs.len()
        + component.ellipses.len()
        + component.pins.len()
        + component.parameters.len()
        + 2
        + implementation_record_count(component)
}

fn component_data_bytes(component: &Component) -> Vec<u8> {
    let mut writer = common::BinaryWriter::default();
    let mut params = common::Params::default();
    params.push("RECORD", "1");
    params.push("LIBREFERENCE", &component.name);
    params.push("COMPONENTDESCRIPTION", &component.description);
    params.push("PARTCOUNT", (component.part_count + 1).to_string());
    params.push("DISPLAYMODECOUNT", "1");
    params.push("OWNERPARTID", "-1");
    params.push("CURRENTPARTID", "1");
    params.push("LIBRARYPATH", "*");
    params.push("SOURCELIBRARYNAME", "*");
    params.push("SHEETPARTFILENAME", "*");
    params.push("TARGETFILENAME", "*");
    params.push("UNIQUEID", stable_unique_id(&component.name, "COMP"));
    params.push("AREACOLOR", "11599871");
    params.push("COLOR", "128");
    params.push("PARTIDLOCKED", "T");
    params.push("DESIGNITEMID", &component.name);
    if !component.pins.is_empty() {
        params.push("ALLPINCOUNT", component.pins.len().to_string());
    }
    writer.write_cstring_param_block(&params);
    for (index, rect) in component.rectangles.iter().enumerate() {
        let mut p = common::Params::default();
        p.push("RECORD", "14");
        push_owned_part(&mut p, rect.owner_part_id);
        p.push_coord("LOCATION.X", rect.corner1.x_raw);
        p.push_coord("LOCATION.Y", rect.corner1.y_raw);
        p.push_coord("CORNER.X", rect.corner2.x_raw);
        p.push_coord("CORNER.Y", rect.corner2.y_raw);
        p.push("LINEWIDTH", rect.line_width_index.to_string());
        p.push_non_zero("COLOR", rect.color_bgr);
        p.push("AREACOLOR", rect.fill_color_bgr.to_string());
        p.push_bool("ISSOLID", rect.is_filled);
        p.push_bool("TRANSPARENT", rect.is_transparent);
        p.push(
            "UNIQUEID",
            stable_unique_id(
                &component.name,
                &format!("RECT{}_{index}", rect.owner_part_id),
            ),
        );
        writer.write_cstring_param_block(&p);
    }
    for (index, label) in component.labels.iter().enumerate() {
        let mut p = common::Params::default();
        p.push("RECORD", "4");
        push_owned_part(&mut p, label.owner_part_id);
        p.push_coord("LOCATION.X", label.location.x_raw);
        p.push_coord("LOCATION.Y", label.location.y_raw);
        p.push("FONTID", "1");
        p.push("TEXT", &label.text);
        p.push_non_zero("COLOR", label.color_bgr);
        p.push_non_zero("ORIENTATION", label.orientation as i32);
        p.push(
            "UNIQUEID",
            stable_unique_id(
                &component.name,
                &format!("TEXT{}_{index}", label.owner_part_id),
            ),
        );
        writer.write_cstring_param_block(&p);
    }
    for (index, polyline) in component.polylines.iter().enumerate() {
        let mut p = common::Params::default();
        p.push("RECORD", "6");
        push_owned_part(&mut p, polyline.owner_part_id);
        p.push("LINEWIDTH", polyline.line_width_index.to_string());
        p.push_non_zero("COLOR", polyline.color_bgr);
        p.push("LOCATIONCOUNT", polyline.points.len().to_string());
        for (point_index, point) in polyline.points.iter().enumerate() {
            p.push_coord(&format!("X{}", point_index + 1), point.x_raw);
            p.push_coord(&format!("Y{}", point_index + 1), point.y_raw);
        }
        p.push(
            "UNIQUEID",
            stable_unique_id(
                &component.name,
                &format!("POLY{}_{index}", polyline.owner_part_id),
            ),
        );
        writer.write_cstring_param_block(&p);
    }
    for (index, arc) in component.arcs.iter().enumerate() {
        let mut p = common::Params::default();
        p.push("RECORD", "12");
        push_owned_part(&mut p, arc.owner_part_id);
        p.push_coord("LOCATION.X", arc.center.x_raw);
        p.push_coord("LOCATION.Y", arc.center.y_raw);
        p.push_coord("RADIUS", arc.radius_raw);
        p.push("LINEWIDTH", arc.line_width_index.to_string());
        if arc.start_angle.abs() > f64::EPSILON {
            p.push("STARTANGLE", format_angle(arc.start_angle));
        }
        p.push("ENDANGLE", format_angle(arc.end_angle));
        p.push_non_zero("COLOR", arc.color_bgr);
        p.push(
            "UNIQUEID",
            stable_unique_id(
                &component.name,
                &format!("ARC{}_{index}", arc.owner_part_id),
            ),
        );
        writer.write_cstring_param_block(&p);
    }
    for (index, ellipse) in component.ellipses.iter().enumerate() {
        let mut p = common::Params::default();
        p.push("RECORD", "8");
        push_owned_part(&mut p, ellipse.owner_part_id);
        p.push_coord("LOCATION.X", ellipse.center.x_raw);
        p.push_coord("LOCATION.Y", ellipse.center.y_raw);
        p.push_coord("RADIUS", ellipse.radius_x_raw);
        p.push_coord("SECONDARYRADIUS", ellipse.radius_y_raw);
        p.push("LINEWIDTH", ellipse.line_width_index.to_string());
        p.push_non_zero("COLOR", ellipse.color_bgr);
        p.push("AREACOLOR", ellipse.fill_color_bgr.to_string());
        p.push_bool("ISSOLID", ellipse.is_filled);
        p.push_bool("TRANSPARENT", ellipse.is_transparent);
        p.push(
            "UNIQUEID",
            stable_unique_id(
                &component.name,
                &format!("ELLIPSE{}_{index}", ellipse.owner_part_id),
            ),
        );
        writer.write_cstring_param_block(&p);
    }
    for pin in &component.pins {
        writer.write_block(0x01, |w| {
            w.write_i32(2);
            w.write_u8(0);
            w.write_i16(pin.owner_part_id.clamp(i16::MIN as i32, i16::MAX as i32) as i16);
            w.write_u8(pin.owner_part_display_mode as u8);
            w.write_u8(0);
            w.write_u8(0);
            w.write_u8(0);
            w.write_u8(0);
            w.write_pascal_short_string("");
            w.write_u8(0);
            w.write_u8(pin.electrical_type);
            w.write_u8(pin_conglomerate(pin));
            w.write_i16(common::dxp_i16(pin.length_raw));
            w.write_i16(common::dxp_i16(pin.location.x_raw));
            w.write_i16(common::dxp_i16(pin.location.y_raw));
            w.write_i32(pin.color_bgr);
            w.write_pin_short_string(&pin.name);
            w.write_pin_short_string(&pin.designator);
            w.write_pascal_short_string("");
            w.write_pascal_short_string("");
            w.write_pascal_short_string("");
        });
    }
    for (index, parameter) in component.parameters.iter().enumerate() {
        let mut p = common::Params::default();
        p.push("RECORD", "41");
        p.push("OWNERPARTID", "-1");
        p.push("LOCATION.X_FRAC", "-5");
        p.push("LOCATION.Y_FRAC", "-15");
        p.push("COLOR", "8388608");
        p.push("FONTID", "1");
        p.push("ISHIDDEN", "T");
        p.push("TEXT", &parameter.value);
        p.push("NAME", &parameter.name);
        p.push(
            "UNIQUEID",
            stable_unique_id(&component.name, &format!("PARAM{index}_{}", parameter.name)),
        );
        writer.write_cstring_param_block(&p);
    }

    write_designator_record(
        &mut writer,
        component,
        -1,
        component.designator_location,
        component.show_designator,
    );
    write_comment_record(
        &mut writer,
        component,
        -1,
        component.comment_location,
        component.show_comment,
    );
    write_implementation_records(&mut writer, component);
    writer.into_inner()
}

fn write_designator_record(
    writer: &mut common::BinaryWriter,
    component: &Component,
    owner_part_id: i32,
    location: common::CoordPoint,
    show: bool,
) {
    let mut params = common::Params::default();
    params.push("RECORD", "34");
    if owner_part_id >= 0 {
        push_owned_part(&mut params, owner_part_id);
    } else {
        params.push("OWNERPARTID", owner_part_id.to_string());
    }
    params.push_coord("LOCATION.X", location.x_raw);
    params.push_coord("LOCATION.Y", location.y_raw);
    params.push("COLOR", "8388608");
    params.push("FONTID", "1");
    params.push("ISHIDDEN", if show { "F" } else { "T" });
    params.push("TEXT", &component.designator_text);
    params.push("NAME", "Designator");
    params.push("READONLYSTATE", "1");
    params.push(
        "UNIQUEID",
        stable_unique_id(&component.name, &format!("DESIGNATOR_{owner_part_id}")),
    );
    writer.write_cstring_param_block(&params);
}

fn write_comment_record(
    writer: &mut common::BinaryWriter,
    component: &Component,
    owner_part_id: i32,
    location: common::CoordPoint,
    show: bool,
) {
    let mut params = common::Params::default();
    params.push("RECORD", "41");
    if owner_part_id >= 0 {
        push_owned_part(&mut params, owner_part_id);
    } else {
        params.push("OWNERPARTID", owner_part_id.to_string());
    }
    params.push_coord("LOCATION.X", location.x_raw);
    params.push_coord("LOCATION.Y", location.y_raw);
    params.push("COLOR", "8388608");
    params.push("FONTID", "1");
    params.push("ISHIDDEN", if show { "F" } else { "T" });
    params.push("TEXT", &component.comment_text);
    params.push("NAME", "Comment");
    params.push(
        "UNIQUEID",
        stable_unique_id(&component.name, &format!("COMMENT_{owner_part_id}")),
    );
    writer.write_cstring_param_block(&params);
}

fn implementation_record_count(component: &Component) -> usize {
    if component.implementations.is_empty() {
        1
    } else {
        1 + component
            .implementations
            .iter()
            .map(|implementation| 3 + implementation.map_definers.len())
            .sum::<usize>()
    }
}

fn write_implementation_records(writer: &mut common::BinaryWriter, component: &Component) {
    let mut list = common::Params::default();
    list.push("RECORD", "44");
    writer.write_cstring_param_block(&list);

    for (implementation_index, implementation) in component.implementations.iter().enumerate() {
        let mut implementation_params = common::Params::default();
        implementation_params.push("RECORD", "45");
        if let Some(description) = implementation.description.as_deref() {
            implementation_params.push("DESCRIPTION", description);
        }
        // MODELNAME is an identity field consumed by AD when it copies the
        // implementation into a placed component.  Supplying a second legacy
        // alias makes some AD versions bind the shell to the alias instead of
        // the native value, so keep exactly one native UTF-8 field here.
        implementation_params.push("MODELNAME", &implementation.model_name);
        implementation_params.push("MODELTYPE", &implementation.model_type);
        implementation_params.push(
            "DATAFILECOUNT",
            implementation.data_file_kinds.len().to_string(),
        );
        for (data_file_index, kind) in implementation.data_file_kinds.iter().enumerate() {
            implementation_params.push(format!("MODELDATAFILEKIND{}", data_file_index + 1), kind);
            if let Some(entity) = implementation.data_file_entities.get(data_file_index) {
                implementation_params.push(
                    format!("MODELDATAFILEENTITY{}", data_file_index + 1),
                    entity,
                );
            }
        }
        implementation_params.push_bool("ISCURRENT", implementation.is_current);
        implementation_params.push(
            "UNIQUEID",
            stable_unique_id(
                &component.name,
                &format!("IMPL{implementation_index}_{}", implementation.model_name),
            ),
        );
        writer.write_cstring_param_block(&implementation_params);

        let mut map_definer_list = common::Params::default();
        map_definer_list.push("RECORD", "46");
        writer.write_cstring_param_block(&map_definer_list);

        for (map_index, map_definer) in implementation.map_definers.iter().enumerate() {
            let mut map_params = common::Params::default();
            map_params.push("RECORD", "47");
            map_params.push("DESINTF", &map_definer.designator_interface);
            map_params.push(
                "DESIMPCOUNT",
                map_definer.designator_implementations.len().to_string(),
            );
            for (designator_index, designator) in
                map_definer.designator_implementations.iter().enumerate()
            {
                map_params.push(format!("DESIMP{designator_index}"), designator);
            }
            map_params.push_bool("ISTRIVIAL", map_definer.is_trivial);
            map_params.push(
                "UNIQUEID",
                stable_unique_id(
                    &component.name,
                    &format!(
                        "MAP{implementation_index}_{map_index}_{}",
                        map_definer.designator_interface
                    ),
                ),
            );
            writer.write_cstring_param_block(&map_params);
        }

        let mut implementation_parameters = common::Params::default();
        implementation_parameters.push("RECORD", "48");
        writer.write_cstring_param_block(&implementation_parameters);
    }
}

fn push_owned_part(params: &mut common::Params, owner_part_id: i32) {
    params.push_bool("ISNOTACCESIBLE", true);
    params.push("OWNERPARTID", owner_part_id.to_string());
}
fn format_angle(angle: f64) -> String {
    format!("{:.3}", common::normalize_angle(angle))
}
fn text_orientation_from_rotation(rotation: f64) -> u8 {
    ((common::normalize_angle(rotation) / 90.0).round() as i32).rem_euclid(4) as u8
}
fn pin_orientation_from_easyeda_rotation(rotation: f64) -> u8 {
    ((common::normalize_angle(180.0 + rotation) / 90.0).round() as i32).rem_euclid(4) as u8
}

fn pin_electrical_type_from_attrs(attrs: Option<&HashMap<String, String>>) -> u8 {
    let Some(value) = common::safe_attr(attrs, "PIN TYPE") else {
        return PIN_ELECTRICAL_PASSIVE;
    };
    match value.trim().to_ascii_uppercase().as_str() {
        "INPUT" | "IN" => 0,
        "BIDIRECTIONAL" | "BIDIRECTIONAL I/O" | "I/O" | "IO" | "INPUT/OUTPUT" => 1,
        "OUTPUT" | "OUT" => 2,
        "POWER" | "POWER INPUT" | "POWER OUTPUT" | "PWR" => 7,
        _ => PIN_ELECTRICAL_PASSIVE,
    }
}
fn pin_root_from_easyeda(pin: &PinRaw) -> (f64, f64) {
    let angle = common::normalize_angle(pin.rotation_degrees);
    let (dx, dy) = if !(45.0..315.0).contains(&angle) {
        (pin.length_units, 0.0)
    } else if angle < 135.0 {
        (0.0, pin.length_units)
    } else if angle < 225.0 {
        (-pin.length_units, 0.0)
    } else {
        (0.0, -pin.length_units)
    };
    (pin.x_units + dx, pin.y_units + dy)
}
fn arc_from_raw(raw: &ArcRaw) -> Option<Arc> {
    let (x1, y1, x2, y2, x3, y3) = (
        raw.start.x_units,
        raw.start.y_units,
        raw.mid.x_units,
        raw.mid.y_units,
        raw.end.x_units,
        raw.end.y_units,
    );
    let divisor = 2.0 * (x1 * (y2 - y3) + x2 * (y3 - y1) + x3 * (y1 - y2));
    if divisor.abs() <= 1e-9 {
        return None;
    }
    let x1_sq = x1 * x1 + y1 * y1;
    let x2_sq = x2 * x2 + y2 * y2;
    let x3_sq = x3 * x3 + y3 * y3;
    let cx = (x1_sq * (y2 - y3) + x2_sq * (y3 - y1) + x3_sq * (y1 - y2)) / divisor;
    let cy = (x1_sq * (x3 - x2) + x2_sq * (x1 - x3) + x3_sq * (x2 - x1)) / divisor;
    let radius = ((x1 - cx).powi(2) + (y1 - cy).powi(2)).sqrt();
    if !radius.is_finite() || radius <= 1e-9 {
        return None;
    }
    let mut start_angle = point_angle_degrees(cx, cy, x1, y1);
    let mid_angle = point_angle_degrees(cx, cy, x2, y2);
    let mut end_angle = point_angle_degrees(cx, cy, x3, y3);
    if !angle_lies_on_ccw_path(start_angle, mid_angle, end_angle) {
        std::mem::swap(&mut start_angle, &mut end_angle);
    }
    Some(Arc {
        center: common::CoordPoint::from_symbol_units(cx, cy),
        radius_raw: common::raw_from_symbol_units(radius),
        start_angle,
        end_angle,
        color_bgr: common::SYMBOL_BGR,
        line_width_index: GRAPHIC_LINE_WIDTH_INDEX,
        owner_part_id: raw.owner_part_id,
    })
}

fn point_angle_degrees(cx: f64, cy: f64, x: f64, y: f64) -> f64 {
    common::normalize_angle((y - cy).atan2(x - cx).to_degrees())
}
fn angle_lies_on_ccw_path(start: f64, mid: f64, end: f64) -> bool {
    angle_delta_ccw(start, mid) <= angle_delta_ccw(start, end) + 1e-6
}
fn angle_delta_ccw(start: f64, end: f64) -> f64 {
    let mut delta = common::normalize_angle(end) - common::normalize_angle(start);
    if delta < 0.0 {
        delta += 360.0;
    }
    delta
}
fn stable_unique_id(name: &str, salt: &str) -> String {
    common::stable_unique_id(name, salt)
}
fn normalize_component_name(name: &str) -> String {
    common::normalize_component_name(name)
}
fn pin_conglomerate(pin: &Pin) -> u8 {
    let mut flags = pin.orientation & 0x03;
    if pin.show_name {
        flags |= 0x08;
    }
    if pin.show_designator {
        flags |= 0x10;
    }
    flags
}

#[derive(Debug, Clone, Copy)]
struct PointUnits {
    x_units: f64,
    y_units: f64,
}
#[derive(Debug, Clone)]
struct PartRaw {
    owner_part_id: i32,
    bounds: common::OptionalBounds,
    pins: Vec<PinRaw>,
    rectangles: Vec<RectRaw>,
    polylines: Vec<PolylineRaw>,
    arcs: Vec<ArcRaw>,
    ellipses: Vec<EllipseRaw>,
    labels: Vec<TextRaw>,
}
impl PartRaw {
    fn new(owner_part_id: i32, declared_bounds: Option<common::Bounds>) -> Self {
        let mut bounds = common::OptionalBounds::default();
        if let Some(bounds_decl) = declared_bounds {
            bounds.update_x(bounds_decl.min_x_units, bounds_decl.max_x_units);
            bounds.update_y(bounds_decl.min_y_units, bounds_decl.max_y_units);
        }
        Self {
            owner_part_id,
            bounds,
            pins: Vec::new(),
            rectangles: Vec::new(),
            polylines: Vec::new(),
            arcs: Vec::new(),
            ellipses: Vec::new(),
            labels: Vec::new(),
        }
    }
    fn has_graphics(&self) -> bool {
        !self.rectangles.is_empty()
            || !self.polylines.is_empty()
            || !self.arcs.is_empty()
            || !self.ellipses.is_empty()
            || !self.labels.is_empty()
    }
    fn has_complex_body(&self) -> bool {
        !self.polylines.is_empty() || !self.arcs.is_empty()
    }
}
#[derive(Debug, Clone)]
struct PinRaw {
    id: String,
    x_units: f64,
    y_units: f64,
    length_units: f64,
    rotation_degrees: f64,
    owner_part_id: i32,
}
#[derive(Debug, Clone, Copy)]
struct RectRaw {
    x1_units: f64,
    y1_units: f64,
    x2_units: f64,
    y2_units: f64,
    owner_part_id: i32,
}
#[derive(Debug, Clone)]
struct PolylineRaw {
    points: Vec<PointUnits>,
    owner_part_id: i32,
}
#[derive(Debug, Clone, Copy)]
struct ArcRaw {
    start: PointUnits,
    mid: PointUnits,
    end: PointUnits,
    owner_part_id: i32,
}
#[derive(Debug, Clone, Copy)]
struct EllipseRaw {
    center_x_units: f64,
    center_y_units: f64,
    radius_x_units: f64,
    radius_y_units: f64,
    owner_part_id: i32,
    is_filled: bool,
    is_transparent: bool,
}
#[derive(Debug, Clone)]
struct TextRaw {
    text: String,
    x_units: f64,
    y_units: f64,
    rotation_degrees: f64,
    owner_part_id: i32,
}
#[derive(Debug)]
struct Pin {
    designator: String,
    name: String,
    location: common::CoordPoint,
    length_raw: i64,
    orientation: u8,
    electrical_type: u8,
    show_name: bool,
    show_designator: bool,
    color_bgr: i32,
    owner_part_id: i32,
    owner_part_display_mode: i32,
}
#[derive(Debug)]
struct Rectangle {
    corner1: common::CoordPoint,
    corner2: common::CoordPoint,
    color_bgr: i32,
    fill_color_bgr: i32,
    is_filled: bool,
    is_transparent: bool,
    line_width_index: i32,
    owner_part_id: i32,
}
#[derive(Debug)]
struct Polyline {
    points: Vec<common::CoordPoint>,
    color_bgr: i32,
    line_width_index: i32,
    owner_part_id: i32,
}
#[derive(Debug)]
struct Arc {
    center: common::CoordPoint,
    radius_raw: i64,
    start_angle: f64,
    end_angle: f64,
    color_bgr: i32,
    line_width_index: i32,
    owner_part_id: i32,
}
#[derive(Debug)]
struct Ellipse {
    center: common::CoordPoint,
    radius_x_raw: i64,
    radius_y_raw: i64,
    color_bgr: i32,
    fill_color_bgr: i32,
    is_filled: bool,
    is_transparent: bool,
    line_width_index: i32,
    owner_part_id: i32,
}
#[derive(Debug)]
struct Label {
    text: String,
    location: common::CoordPoint,
    orientation: u8,
    color_bgr: i32,
    owner_part_id: i32,
}
#[derive(Debug)]
pub struct Component {
    name: String,
    description: String,
    designator_text: String,
    show_designator: bool,
    designator_location: common::CoordPoint,
    comment_text: String,
    show_comment: bool,
    comment_location: common::CoordPoint,
    parameters: Vec<SchlibParameter>,
    implementations: Vec<Implementation>,
    part_count: usize,
    pins: Vec<Pin>,
    rectangles: Vec<Rectangle>,
    polylines: Vec<Polyline>,
    arcs: Vec<Arc>,
    ellipses: Vec<Ellipse>,
    labels: Vec<Label>,
}

#[derive(Debug)]
struct Implementation {
    description: Option<String>,
    model_name: String,
    model_type: String,
    is_current: bool,
    data_file_kinds: Vec<String>,
    data_file_entities: Vec<String>,
    map_definers: Vec<MapDefiner>,
}

#[derive(Debug)]
struct MapDefiner {
    designator_interface: String,
    designator_implementations: Vec<String>,
    is_trivial: bool,
}

#[cfg(test)]
mod tests {
    use super::{
        SchlibMetadata, SchlibParameter, build_component_from_payload,
        build_component_from_payload_with_metadata, pin_orientation_from_easyeda_rotation,
        write_schlib_from_payload_with_metadata, write_schlib_library,
    };
    use crate::schlib::common;
    use serde_json::json;
    use std::fs::File;
    use std::io::Read;
    use std::time::{SystemTime, UNIX_EPOCH};

    fn sample_payload() -> serde_json::Value {
        json!({"result": {"dataStr": r#"["DOCTYPE","SYMBOL","1.1"]
["PART","U.1",{"BBOX":[-10,-10,10,10]}]
["RECT","body",-10,-10,10,10,0,0,0,"st1",0]
["ATTR","root1","","Symbol","TEST",false,false,null,null,0,"st3",0]
["ATTR","root2","","Designator","U?",false,false,null,null,0,"st3",0]
["PIN","p1",1,null,-20,0,10,0,null,0,0,1]
["ATTR","p1n","p1","NAME","A",false,true,-5,0,0,"st3",0]
["ATTR","p1d","p1","NUMBER","1",false,true,-10,0,0,"st4",0]
["ATTR","p1t","p1","Pin Type","Input",false,false,-20,0,0,"st2",0]
["PIN","p2",1,null,20,0,10,180,null,0,0,1]
["ATTR","p2n","p2","NAME","B",false,true,5,0,0,"st3",0]
["ATTR","p2d","p2","NUMBER","2",false,true,10,0,0,"st4",0]
["ATTR","p2t","p2","Pin Type","Power",false,false,20,0,0,"st2",0]"#}})
    }

    fn multi_part_payload() -> serde_json::Value {
        json!({"dataStr": r#"["DOCTYPE","SYMBOL","1.1"]
["PART","U.1",{"BBOX":[-10,-10,10,10]}]
["RECT","body-a",-10,-10,10,10,0,0,0,"st1",0]
["PIN","pin-a",1,null,-20,0,10,0,null,0,0,1]
["ATTR","pin-a-name","pin-a","NAME","A",false,true,-5,0,0,"st3",0]
["ATTR","pin-a-number","pin-a","NUMBER","1",false,true,-10,0,0,"st4",0]
["PART","U.2",{"BBOX":[-10,-10,10,10]}]
["RECT","body-b",-10,-10,10,10,0,0,0,"st1",0]
["PIN","pin-b",1,null,20,0,10,180,null,0,0,1]
["ATTR","pin-b-name","pin-b","NAME","B",false,true,5,0,0,"st3",0]
["ATTR","pin-b-number","pin-b","NUMBER","2",false,true,10,0,0,"st4",0]"#})
    }

    #[test]
    fn preserves_easyeda_part_rows_as_altium_symbol_units() {
        let component = build_component_from_payload(&multi_part_payload(), "MULTI_UNIT").unwrap();

        assert_eq!(component.part_count, 2);
        let owners: Vec<(&str, i32)> = component
            .pins
            .iter()
            .map(|pin| (pin.designator.as_str(), pin.owner_part_id))
            .collect();
        assert_eq!(owners, [("1", 1), ("2", 2)]);
    }

    #[test]
    fn aligns_multi_part_geometry_with_designator_above_and_comment_below() {
        let payload = json!({"dataStr": r#"["DOCTYPE","SYMBOL","1.1"]
["PART","U.1",{"BBOX":[-10,-10,10,10]}]
["RECT","body-a",-10,-10,10,10,0,0,0,"st1",0]
["PIN","pin-a",1,null,-10,0,10,0,null,0,0,1]
["PART","U.2",{"BBOX":[-30,-40,30,40]}]
["RECT","body-b",-30,-40,30,40,0,0,0,"st1",0]
["PIN","pin-b",1,null,-10,0,10,0,null,0,0,1]"#});
        let component = build_component_from_payload(&payload, "MULTI_OVERLAYS").unwrap();
        let data_bytes = super::component_data_bytes(&component);
        let data = String::from_utf8_lossy(&data_bytes);

        let first = component
            .rectangles
            .iter()
            .find(|rectangle| rectangle.owner_part_id == 1)
            .unwrap();
        let second = component
            .rectangles
            .iter()
            .find(|rectangle| rectangle.owner_part_id == 2)
            .unwrap();
        assert_eq!(first.corner1.x_raw, common::raw_from_symbol_units(-30.0));
        assert_eq!(first.corner1.y_raw, common::raw_from_symbol_units(20.0));
        assert_eq!(second.corner1.x_raw, common::raw_from_symbol_units(-30.0));
        assert_eq!(second.corner1.y_raw, common::raw_from_symbol_units(-40.0));
        let first_pin = component
            .pins
            .iter()
            .find(|pin| pin.owner_part_id == 1)
            .unwrap();
        let second_pin = component
            .pins
            .iter()
            .find(|pin| pin.owner_part_id == 2)
            .unwrap();
        assert_eq!(
            first_pin.location.x_raw,
            common::raw_from_symbol_units(-20.0)
        );
        assert_eq!(
            first_pin.location.y_raw,
            common::raw_from_symbol_units(30.0)
        );
        assert_eq!(second_pin.location.x_raw, 0);
        assert_eq!(second_pin.location.y_raw, 0);
        assert_eq!(data.matches("|RECORD=34|").count(), 1);
        assert!(data.contains(
            "|RECORD=34|OWNERPARTID=-1|LOCATION.X=-30|LOCATION.Y=45|COLOR=8388608|FONTID=1|ISHIDDEN=F|TEXT=*|NAME=Designator|"
        ));
        assert!(data.contains(
            "|RECORD=41|OWNERPARTID=-1|LOCATION.X=-30|LOCATION.Y=60|COLOR=8388608|FONTID=1|ISHIDDEN=T|TEXT=MULTI_OVERLAYS|NAME=Comment|"
        ));
    }

    #[test]
    fn normalizes_typographic_minus_in_exported_pin_names() {
        let payload = json!({"dataStr": r#"["DOCTYPE","SYMBOL","1.1"]
["PART","U.1",{"BBOX":[-10,-10,10,10]}]
["PIN","pin-1",1,null,-20,0,10,0,null,0,0,1]
["ATTR","pin-name","pin-1","NAME","–IN",false,true,-5,0,0,"st3",0]
["ATTR","pin-number","pin-1","NUMBER","1",false,true,-10,0,0,"st4",0]"#});

        let component = build_component_from_payload(&payload, "PIN_TEXT").unwrap();

        assert_eq!(component.pins[0].name, "-IN");
    }

    #[test]
    fn keeps_valid_pin_names_and_designators_visible() {
        let component =
            build_component_from_payload(&sample_payload(), "VISIBLE_PIN_TEXT").unwrap();

        assert!(component.pins.iter().all(|pin| pin.show_name));
        assert!(component.pins.iter().all(|pin| pin.show_designator));
    }

    #[test]
    fn places_default_designator_at_complete_symbol_top_left() {
        let component =
            build_component_from_payload(&sample_payload(), "DESIGNATOR_LOCATION").unwrap();

        assert_eq!(
            component.designator_location.x_raw,
            common::raw_from_symbol_units(-20.0)
        );
        assert_eq!(
            component.designator_location.y_raw,
            common::raw_from_symbol_units(15.0)
        );
    }

    #[test]
    fn places_default_comment_below_the_complete_symbol_bounds() {
        let component =
            build_component_from_payload(&sample_payload(), "COMMENT_LOCATION").unwrap();

        assert_eq!(
            component.comment_location.x_raw,
            common::raw_from_symbol_units(-20.0)
        );
        assert_eq!(
            component.comment_location.y_raw,
            common::raw_from_symbol_units(-25.0)
        );
    }

    #[test]
    fn expands_symbol_bounds_for_existing_text_before_placing_comment() {
        let payload = json!({"dataStr": r#"["DOCTYPE","SYMBOL","1.1"]
["PART","U.1",{"BBOX":[-10,-10,10,10]}]
["RECT","body",-10,-10,10,10,0,0,0,"st1",0]
["TEXT","label",0,-30,0,"Existing label","st3",0]"#});

        let component = build_component_from_payload(&payload, "TEXT_CLEARANCE").unwrap();

        assert_eq!(
            component.comment_location.y_raw,
            common::raw_from_symbol_units(-57.0)
        );
    }

    #[test]
    fn hides_two_pin_resistor_capacitor_and_inductor_numbers_without_losing_data() {
        for designator in ["R?", "C?", "L?"] {
            let metadata = SchlibMetadata {
                designator: Some(designator.to_string()),
                ..SchlibMetadata::default()
            };
            let component = build_component_from_payload_with_metadata(
                &sample_payload(),
                "TWO_PIN_PASSIVE",
                &metadata,
            )
            .unwrap();

            assert_eq!(
                component
                    .pins
                    .iter()
                    .map(|pin| pin.designator.as_str())
                    .collect::<Vec<_>>(),
                ["1", "2"]
            );
            assert!(component.pins.iter().all(|pin| !pin.show_designator));
            assert!(component.pins.iter().all(|pin| pin.show_name));
        }
    }

    #[test]
    fn two_terminal_inputs_are_passive_without_changing_pin_identity() {
        let payload = json!({"dataStr": r#"["DOCTYPE","SYMBOL","1.1"]
["PART","MLCC.1",{"BBOX":[-5,-8,5,8]}]
["ATTR","d","","Designator","C?",false,false,0,0,0,"st3",0]
["PIN","p1",1,null,-15,0,10,0,null,0,0,1]
["ATTR","a","p1","NUMBER","1",false,true,0,0,0,"st",0]
["ATTR","b","p1","Pin Type","IN",false,false,0,0,0,"st",0]
["PIN","p2",1,null,15,0,10,180,null,0,0,1]
["ATTR","c","p2","NUMBER","2",false,true,0,0,0,"st",0]
["ATTR","e","p2","Pin Type","INPUT",false,false,0,0,0,"st",0]"#});
        let component = build_component_from_payload(&payload, "MLCC").unwrap();
        assert_eq!(component.pins.len(), 2);
        for (index, pin) in component.pins.iter().enumerate() {
            assert_eq!(pin.designator, (index + 1).to_string());
            assert_eq!(pin.electrical_type, super::PIN_ELECTRICAL_PASSIVE);
        }
    }

    #[test]
    fn hides_duplicate_numeric_pin_names_for_two_pin_passives() {
        let payload = json!({"dataStr": r#"["DOCTYPE","SYMBOL","1.1"]
["PART","R.1",{"BBOX":[-10,-5,10,5]}]
["ATTR","root-designator","","Designator","R?",false,true,0,0,0,"st3",0]
["PIN","left",1,null,-20,0,10,0,null,0,0,1]
["ATTR","left-name","left","NAME","1",false,true,0,0,0,"st3",0]
["ATTR","left-number","left","NUMBER","1",false,true,0,0,0,"st4",0]
["PIN","right",1,null,20,0,10,180,null,0,0,1]
["ATTR","right-name","right","NAME","2",false,true,0,0,0,"st3",0]
["ATTR","right-number","right","NUMBER","2",false,true,0,0,0,"st4",0]"#});

        let component = build_component_from_payload(&payload, "RESISTOR").unwrap();

        assert!(component.pins.iter().all(|pin| !pin.show_designator));
        assert!(component.pins.iter().all(|pin| !pin.show_name));
        assert_eq!(component.pins[0].designator, "1");
        assert_eq!(component.pins[1].designator, "2");
    }

    #[test]
    fn explicit_visibility_takes_precedence_over_passive_defaults() {
        let metadata = SchlibMetadata {
            designator: Some("C?".to_string()),
            show_pin_names: Some(false),
            show_pin_designators: Some(true),
            ..SchlibMetadata::default()
        };
        let component = build_component_from_payload_with_metadata(
            &sample_payload(), "POLARIZED_CAP", &metadata
        ).unwrap();
        assert_eq!(component.pins.len(), 2);
        assert!(component.pins.iter().all(|pin| pin.show_designator && !pin.show_name));
    }

    #[test]
    fn keeps_two_pin_non_passive_numbers_visible() {
        let metadata = SchlibMetadata {
            designator: Some("D?".to_string()),
            ..SchlibMetadata::default()
        };
        let component =
            build_component_from_payload_with_metadata(&sample_payload(), "DIODE", &metadata)
                .unwrap();

        assert!(component.pins.iter().all(|pin| pin.show_designator));
    }

    #[test]
    fn preserves_c171434_hidden_pin_text_without_losing_pin_data() {
        let payload = json!({"dataStr": r#"["DOCTYPE","SYMBOL","1.1"]
["PART","SPZ1HM101F09O00RAXXX.1",{"BBOX":[-10.5,-4.5,10.5,8]}]
["PIN","e3",1,null,0,20,17,270,null,0,0,1]
["ATTR","e4","e3","NAME","1",false,false,3,-1.91498,90,"st4",0]
["ATTR","e5","e3","NUMBER","1",false,false,-1,7.08502,90,"st3",0]"#});

        let component = build_component_from_payload(&payload, "C171434").unwrap();
        let pin = &component.pins[0];

        assert_eq!(pin.name, "1");
        assert_eq!(pin.designator, "1");
        assert!(!pin.show_name);
        assert!(!pin.show_designator);
    }

    #[test]
    fn maps_easyeda_screen_rotations_to_altium_pin_orientations() {
        assert_eq!(pin_orientation_from_easyeda_rotation(0.0), 2); // Left
        assert_eq!(pin_orientation_from_easyeda_rotation(90.0), 3); // Down
        assert_eq!(pin_orientation_from_easyeda_rotation(180.0), 0); // Right
        assert_eq!(pin_orientation_from_easyeda_rotation(270.0), 1); // Up
    }

    #[test]
    fn converts_easyeda_pin_tips_to_altium_body_roots() {
        let component = build_component_from_payload(&sample_payload(), "TEST").unwrap();
        let left = &component.pins[0];
        let right = &component.pins[1];

        assert_eq!(left.location.x_raw, common::raw_from_symbol_units(-10.0));
        assert_eq!(left.location.y_raw, common::raw_from_symbol_units(0.0));
        assert_eq!(left.orientation, 2);
        assert_eq!(left.electrical_type, 0);
        assert_eq!(right.location.x_raw, common::raw_from_symbol_units(10.0));
        assert_eq!(right.location.y_raw, common::raw_from_symbol_units(0.0));
        assert_eq!(right.orientation, 0);
        assert_eq!(right.electrical_type, 7);
    }

    #[test]
    fn preserves_vertical_pin_roots_without_y_axis_mirroring() {
        let payload = json!({"dataStr": r#"["DOCTYPE","SYMBOL","1.1"]
["PART","U.1",{"BBOX":[-10,-30,10,30]}]
["PIN","top",1,null,0,-30,10,90,null,0,0,1]
["ATTR","top-number","top","NUMBER","1",false,true,0,0,0,"st4",0]
["PIN","bottom",1,null,0,30,10,270,null,0,0,1]
["ATTR","bottom-number","bottom","NUMBER","2",false,true,0,0,0,"st4",0]"#});

        let component = build_component_from_payload(&payload, "VERTICAL").unwrap();
        let top = &component.pins[0];
        let bottom = &component.pins[1];

        assert_eq!(top.location.y_raw, common::raw_from_symbol_units(-20.0));
        assert_eq!(top.orientation, 3);
        assert_eq!(bottom.location.y_raw, common::raw_from_symbol_units(20.0));
        assert_eq!(bottom.orientation, 1);
    }

    #[test]
    fn maps_easyeda_pin_type_aliases_to_altium_electrical_types() {
        let payload = json!({"dataStr": r#"["DOCTYPE","SYMBOL","1.1"]
["PART","U.1",{"BBOX":[-10,-10,10,10]}]
["PIN","in",1,null,-20,0,10,0,null,0,0,1]
["ATTR","in-type","in","Pin Type","IN",false,false,0,0,0,"st2",0]
["PIN","out",1,null,20,0,10,180,null,0,0,1]
["ATTR","out-type","out","Pin Type","OUT",false,false,0,0,0,"st2",0]
["PIN","io",1,null,0,-20,10,90,null,0,0,1]
["ATTR","io-type","io","Pin Type","I/O",false,false,0,0,0,"st2",0]
["PIN","power",1,null,0,20,10,270,null,0,0,1]
["ATTR","power-type","power","Pin Type","Power",false,false,0,0,0,"st2",0]
["PIN","undefined",1,null,-20,10,10,0,null,0,0,1]
["ATTR","undefined-type","undefined","Pin Type","Undefined",false,false,0,0,0,"st2",0]"#});

        let component = build_component_from_payload(&payload, "PIN_TYPES").unwrap();

        assert_eq!(
            component
                .pins
                .iter()
                .map(|pin| pin.electrical_type)
                .collect::<Vec<_>>(),
            [0, 2, 1, 7, 4]
        );
    }

    #[test]
    fn writes_metadata_records_into_schlib() {
        let timestamp = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        let path = std::env::temp_dir().join(format!("npnp_schlib_meta_{timestamp}.SchLib"));
        let metadata = SchlibMetadata {
            description: Some("Capacitance tolerance: ±20%;".to_string()),
            designator: Some("U?".to_string()),
            comment: Some("={Manufacturer Part}".to_string()),
            parameters: vec![
                SchlibParameter {
                    name: "Footprint".to_string(),
                    value: "LQFN-56_L7.0-W7.0-P0.4-EP".to_string(),
                },
                SchlibParameter {
                    name: "Manufacturer".to_string(),
                    value: "Raspberry Pi".to_string(),
                },
            ],
            footprint_model_name: Some("插件,D8xL9mm".to_string()),
            footprint_library_file: Some("拓元.PcbLib".to_string()),
            ..SchlibMetadata::default()
        };

        write_schlib_from_payload_with_metadata(&sample_payload(), "TEST/COMP", &metadata, &path)
            .unwrap();

        let file = File::open(&path).unwrap();
        let mut compound = cfb::CompoundFile::open(file).unwrap();
        let mut data_stream = compound.open_stream("/TEST_COMP/Data").unwrap();
        let mut data = Vec::new();
        data_stream.read_to_end(&mut data).unwrap();
        let data_text = String::from_utf8_lossy(&data);

        let mut utf8_description = b"|%UTF8%COMPONENTDESCRIPTION=".to_vec();
        utf8_description.extend_from_slice("Capacitance tolerance: ±20%;".as_bytes());
        assert!(
            data.windows(utf8_description.len())
                .any(|window| window == utf8_description.as_slice())
        );
        assert!(
            !data
                .windows(b"|COMPONENTDESCRIPTION=Capacitance".len())
                .any(|window| window == b"|COMPONENTDESCRIPTION=Capacitance")
        );
        assert!(data_text.contains("|RECORD=34|"));
        assert!(data_text.contains("|NAME=Designator|"));
        assert!(data_text.contains("|TEXT=U?|"));
        assert!(data_text.contains("|RECORD=34|OWNERPARTID=-1|LOCATION.X=-20|LOCATION.Y=15|"));
        assert!(data_text.contains("|NAME=Comment|"));
        assert!(data_text.contains("|TEXT=={Manufacturer Part}|"));
        assert!(data_text.contains("|NAME=Footprint|"));
        assert!(data_text.contains("|TEXT=LQFN-56_L7.0-W7.0-P0.4-EP|"));
        assert!(data_text.contains("|NAME=Manufacturer|"));
        assert!(data_text.contains("|TEXT=Raspberry Pi|"));
        assert!(data_text.contains("|RECORD=45|"));
        let mut utf8_model_name = b"|%UTF8%MODELNAME=".to_vec();
        utf8_model_name.extend_from_slice("插件,D8xL9mm".as_bytes());
        assert!(
            data.windows(utf8_model_name.len())
                .any(|window| window == utf8_model_name.as_slice())
        );
        assert!(
            !data
                .windows(b"|MODELNAME=".len())
                .any(|window| window == b"|MODELNAME=")
        );
        assert!(data_text.contains("|MODELTYPE=PCBLIB|"));
        assert!(data_text.contains("|MODELDATAFILEKIND1=PCBLib|"));
        let mut utf8_library_name = b"|%UTF8%MODELDATAFILEENTITY1=".to_vec();
        utf8_library_name.extend_from_slice("拓元.PcbLib".as_bytes());
        assert!(
            data.windows(utf8_library_name.len())
                .any(|window| window == utf8_library_name.as_slice())
        );
        assert!(
            !data
                .windows(b"|MODELDATAFILEENTITY1=".len())
                .any(|window| window == b"|MODELDATAFILEENTITY1=")
        );
        assert!(data_text.contains("|RECORD=46"));
        assert!(data_text.contains("|RECORD=47|"));
        assert!(data_text.contains("|DESINTF=1|"));
        assert!(data_text.contains("|DESIMP0=1|"));
        assert!(data_text.contains("|RECORD=48"));
    }

    #[test]
    fn writes_multi_component_schlib_with_unique_section_keys() {
        let timestamp = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        let path = std::env::temp_dir().join(format!("npnp_schlib_multi_{timestamp}.SchLib"));
        let name_a = format!("{}1", "A".repeat(31));
        let name_b = format!("{}2", "A".repeat(31));
        let component_a = build_component_from_payload(&sample_payload(), &name_a).unwrap();
        let component_b = build_component_from_payload(&sample_payload(), &name_b).unwrap();

        write_schlib_library(&[component_a, component_b], &path).unwrap();

        let file = File::open(&path).unwrap();
        let mut compound = cfb::CompoundFile::open(file).unwrap();
        let mut header_stream = compound.open_stream("/FileHeader").unwrap();
        let mut header = Vec::new();
        header_stream.read_to_end(&mut header).unwrap();
        let header_text = String::from_utf8_lossy(&header);
        assert!(header_text.contains("|COMPCOUNT=2|"));

        let mut section_keys_stream = compound.open_stream("/SectionKeys").unwrap();
        let mut section_keys = Vec::new();
        section_keys_stream.read_to_end(&mut section_keys).unwrap();
        let section_keys_text = String::from_utf8_lossy(&section_keys);
        assert!(section_keys_text.contains("|KeyCount=2|"));

        let first_key = "A".repeat(31);
        let second_key = format!("{}{}", "A".repeat(29), "_2");
        assert!(compound.open_stream(&format!("/{first_key}/Data")).is_ok());
        assert!(compound.open_stream(&format!("/{second_key}/Data")).is_ok());

        std::fs::remove_file(path).ok();
    }

    #[test]
    fn schematic_graphics_use_black_outline_colors() {
        let component = build_component_from_payload(&sample_payload(), "TEST/COMP").unwrap();

        assert!(
            component
                .rectangles
                .iter()
                .all(|item| item.color_bgr == common::SYMBOL_BGR)
        );
        assert!(
            component
                .polylines
                .iter()
                .all(|item| item.color_bgr == common::SYMBOL_BGR)
        );
        assert!(
            component
                .labels
                .iter()
                .all(|item| item.color_bgr == common::SYMBOL_BGR)
        );
        assert!(
            component
                .pins
                .iter()
                .all(|item| item.color_bgr == common::SYMBOL_BGR)
        );
    }
}
