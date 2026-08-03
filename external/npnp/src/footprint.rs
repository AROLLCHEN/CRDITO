use serde_json::Value;
use std::collections::HashMap;

use crate::error::{AppError, Result};
use crate::pcblib::{
    CoordPoint, LAYER_BOTTOM, LAYER_BOTTOM_OVERLAY, LAYER_BOTTOM_SOLDER, LAYER_MECHANICAL_1,
    LAYER_MECHANICAL_2, LAYER_MECHANICAL_5, LAYER_MECHANICAL_6, LAYER_MECHANICAL_9, LAYER_MULTI,
    LAYER_TOP, LAYER_TOP_OVERLAY, LAYER_TOP_SOLDER, PAD_HOLE_ROUND, PAD_HOLE_SLOT, PAD_HOLE_SQUARE,
    PAD_SHAPE_OCTAGONAL, PAD_SHAPE_RECTANGULAR, PAD_SHAPE_ROUND, PAD_SHAPE_ROUNDED_RECTANGLE,
    PcbArc, PcbComponent, PcbComponentBody, PcbLibrary, PcbModel, PcbPad, PcbRegion, PcbTrack,
    stable_guid,
};
use crate::util::{nested_string, sanitize_filename, value_to_string};

const FOOTPRINT_UNIT_TO_MM: f64 = 0.0254;
const RAW_PER_MIL: f64 = 10_000.0;
const DEFAULT_GRAPHIC_WIDTH_MM: f64 = 0.05;
const CIRCLE_SEGMENTS: usize = 32;
const PATH_ARC_SEGMENT_DEGREES: f64 = 10.0;
const ROUNDED_RECT_CORNER_SEGMENTS: usize = 8;
const RECT_EDGE_TOLERANCE_UNITS: f64 = 0.01;
const CUSTOM_PAD_SYMMETRY_TOLERANCE_UNITS: f64 = 0.1;
const CUSTOM_PAD_EDGE_APPROXIMATION_UNITS: f64 = 0.25;
const CUSTOM_PAD_MAX_BAND_SUBDIVISIONS: usize = 64;
const DEFAULT_CORNER_RADIUS_PERCENTAGE: u8 = 25;
const MIN_COMPONENT_BODY_HEIGHT_MM: f64 = 0.2;
const CUSTOM_PAD_HOTSPOT_UNITS: f64 = 2.3792;
const DEFAULT_PAD_SOLDER_MASK_EXPANSION_MIL: f64 = 1.969;
pub fn build_pcblib_from_payload(
    payload: &Value,
    component_name: &str,
    step_bytes: Option<&[u8]>,
) -> Result<PcbLibrary> {
    let rows = parse_easyeda_rows(payload)?;
    let model_3d = parse_footprint_3d_model(payload);
    let mut pads = Vec::new();
    let mut overlay_polys = Vec::new();
    let mut overlay_circles = Vec::new();
    let mut overlay_arcs = Vec::new();
    let mut overlay_regions = Vec::new();
    let mut multilayer_fill_circles = Vec::new();
    let mut bounds = Bounds::default();
    let mut body_bounds = Bounds::default();
    let mut fallback_designator = 1usize;

    for row in &rows {
        let Some(row_type) = row.first().and_then(Value::as_str) else {
            continue;
        };
        match row_type.trim().to_ascii_uppercase().as_str() {
            "PAD" => {
                let layer_code = row_i32(row, 4, 1);
                let mut designator = row_string(row, 5);
                if designator.trim().is_empty() {
                    designator = fallback_designator.to_string();
                    fallback_designator += 1;
                }
                let mut x = row_f64(row, 6, 0.0);
                let mut y = row_f64(row, 7, 0.0);
                // Item 8 is always the copper-pad orientation. Item 14 is the
                // drill direction relative to that pad. Zero is a valid pad
                // angle, not a marker for an alternate record layout.
                let rotation = normalize_angle(row_f64(row, 8, 0.0));
                let drill_direction = normalize_angle(row_f64(row, 14, 0.0));
                let (hole, hole_slot, hole_shape) = parse_pad_hole(row.get(11))
                    .or_else(|| parse_pad_hole(row.get(9)))
                    .unwrap_or_else(|| (0.0, 0.0, "ROUND".to_string()));
                let mut width: f64 = 10.0;
                let mut height: f64 = 10.0;
                let mut shape = "ROUND".to_string();
                let mut polygon_points = None;
                if let Some(Value::Array(shape_array)) = row.get(10) {
                    shape =
                        value_string(shape_array.first()).unwrap_or_else(|| "ROUND".to_string());
                    if shape.eq_ignore_ascii_case("POLY") {
                        if let Some(poly_shape) = shape_array.get(1) {
                            let poly_raw_points = parse_path_raw_points(poly_shape);
                            if let Some(poly_bounds) = Bounds::from_raw_points(&poly_raw_points) {
                                width = width.max(poly_bounds.max_x - poly_bounds.min_x);
                                height = height.max(poly_bounds.max_y - poly_bounds.min_y);
                                if let Some(rect) = axis_aligned_rect_from_points(&poly_raw_points)
                                {
                                    shape = "RECT".to_string();
                                    x = rect.center_x;
                                    y = rect.center_y;
                                    width = rect.width;
                                    height = rect.height;
                                } else if poly_raw_points.len() >= 3 {
                                    polygon_points = Some(poly_raw_points);
                                }
                            }
                        }
                    } else {
                        width = value_f64(shape_array.get(1)).unwrap_or(width);
                        height = value_f64(shape_array.get(2)).unwrap_or(width);
                    }
                }
                if width <= 0.0 {
                    width = 10.0;
                }
                if height <= 0.0 {
                    height = width;
                }
                pads.push(PadRaw {
                    designator,
                    x,
                    y,
                    width,
                    height,
                    hole: hole.max(0.0),
                    hole_slot: hole_slot.max(hole),
                    hole_shape,
                    rotation,
                    drill_direction,
                    layer_code,
                    shape,
                    polygon_points,
                    custom_mask_expansion_units: value_f64(row.get(17))
                        .filter(|value| *value > 0.0)
                        .or_else(|| value_f64(row.get(18)).filter(|value| *value > 0.0)),
                });
                bounds.update_span(
                    x - width / 2.0,
                    x + width / 2.0,
                    y - height / 2.0,
                    y + height / 2.0,
                );
            }
            "POLY" => {
                let layer_code = row_i32(row, 4, -1);
                let stroke = row_f64(row, 5, 6.0);
                let Some(shape_value) = row.get(6) else {
                    continue;
                };
                if let Some(circle) = try_parse_circle_shape(shape_value) {
                    if is_component_body_layer(layer_code) {
                        body_bounds.update_span(
                            circle.cx - circle.radius,
                            circle.cx + circle.radius,
                            circle.cy - circle.radius,
                            circle.cy + circle.radius,
                        );
                        continue;
                    }
                    if !is_overlay_layer(layer_code) {
                        continue;
                    }
                    bounds.update_span(
                        circle.cx - circle.radius,
                        circle.cx + circle.radius,
                        circle.cy - circle.radius,
                        circle.cy + circle.radius,
                    );
                    overlay_circles.push(CircleRaw {
                        layer_code,
                        width: stroke,
                        cx: circle.cx,
                        cy: circle.cy,
                        radius: circle.radius,
                    });
                    continue;
                }
                let raw_points = parse_path_raw_points(shape_value);
                if raw_points.len() < 2 {
                    continue;
                }
                if is_component_body_layer(layer_code) {
                    body_bounds.update_from_raw_points(&raw_points);
                    continue;
                }
                if !is_overlay_layer(layer_code) {
                    continue;
                }
                bounds.update_from_raw_points(&raw_points);
                overlay_polys.push(PolyRaw {
                    layer_code,
                    width: stroke,
                    points: raw_points.into_iter().map(raw_point_to_coord).collect(),
                });
            }
            "FILL" => {
                let layer_code = row_i32(row, 4, -1);
                let Some(shape_value) = row.get(7) else {
                    continue;
                };
                if layer_code == 12 {
                    for shape in fill_shape_values(shape_value) {
                        if let Some(circle) = try_parse_circle_shape(shape) {
                            bounds.update_span(
                                circle.cx - circle.radius,
                                circle.cx + circle.radius,
                                circle.cy - circle.radius,
                                circle.cy + circle.radius,
                            );
                            multilayer_fill_circles.push(CircleRaw {
                                layer_code,
                                width: row_f64(row, 5, 0.0),
                                cx: circle.cx,
                                cy: circle.cy,
                                radius: circle.radius,
                            });
                            continue;
                        }
                        let raw_points = parse_path_raw_points(shape);
                        if raw_points.len() < 3 {
                            continue;
                        }
                        bounds.update_from_raw_points(&raw_points);
                        let mut points: Vec<CoordPoint> =
                            raw_points.into_iter().map(raw_point_to_coord).collect();
                        if points.first() != points.last() {
                            if let Some(first) = points.first().copied() {
                                points.push(first);
                            }
                        }
                        overlay_regions.push(RegionRaw { layer_code, points });
                    }
                    continue;
                }
                if is_component_body_layer(layer_code) {
                    for shape in fill_shape_values(shape_value) {
                        if let Some(circle) = try_parse_circle_shape(shape) {
                            body_bounds.update_span(
                                circle.cx - circle.radius,
                                circle.cx + circle.radius,
                                circle.cy - circle.radius,
                                circle.cy + circle.radius,
                            );
                            continue;
                        }
                        let raw_points = parse_path_raw_points(shape);
                        if raw_points.len() < 3 {
                            continue;
                        }
                        body_bounds.update_from_raw_points(&raw_points);
                    }
                    continue;
                }
                if !is_overlay_layer(layer_code) {
                    continue;
                }
                for shape in fill_shape_values(shape_value) {
                    if let Some(circle) = try_parse_circle_shape(shape) {
                        bounds.update_span(
                            circle.cx - circle.radius,
                            circle.cx + circle.radius,
                            circle.cy - circle.radius,
                            circle.cy + circle.radius,
                        );
                        overlay_regions.push(RegionRaw {
                            layer_code,
                            points: circle_region(circle.cx, circle.cy, circle.radius),
                        });
                        continue;
                    }
                    let raw_points = parse_path_raw_points(shape);
                    if raw_points.len() < 3 {
                        continue;
                    }
                    bounds.update_from_raw_points(&raw_points);
                    let mut points: Vec<CoordPoint> =
                        raw_points.into_iter().map(raw_point_to_coord).collect();
                    if points.first() != points.last() {
                        if let Some(first) = points.first().copied() {
                            points.push(first);
                        }
                    }
                    overlay_regions.push(RegionRaw { layer_code, points });
                }
            }
            "TRACK" => {
                let layer_code = row_i32(row, 4, -1);
                let stroke = row_f64(row, 5, 6.0);
                let x1 = row_f64(row, 6, 0.0);
                let y1 = row_f64(row, 7, 0.0);
                let x2 = row_f64(row, 8, 0.0);
                let y2 = row_f64(row, 9, 0.0);
                if is_component_body_layer(layer_code) {
                    body_bounds.update_span(x1, x2, y1, y2);
                    continue;
                }
                if !is_overlay_layer(layer_code) {
                    continue;
                }
                bounds.update_span(x1, x2, y1, y2);
                overlay_polys.push(PolyRaw {
                    layer_code,
                    width: stroke,
                    points: vec![coord_from_easy_units(x1, y1), coord_from_easy_units(x2, y2)],
                });
            }
            "RECT" => {
                let layer_code = row_i32(row, 4, -1);
                let stroke = row_f64(row, 5, 6.0);
                let x1 = row_f64(row, 6, 0.0);
                let y1 = row_f64(row, 7, 0.0);
                let x2 = row_f64(row, 8, x1);
                let y2 = row_f64(row, 9, y1);
                if is_component_body_layer(layer_code) {
                    body_bounds.update_span(x1, x2, y1, y2);
                    continue;
                }
                if !is_overlay_layer(layer_code) {
                    continue;
                }
                bounds.update_span(x1, x2, y1, y2);
                overlay_polys.push(PolyRaw {
                    layer_code,
                    width: stroke,
                    points: vec![
                        coord_from_easy_units(x1, y1),
                        coord_from_easy_units(x2, y1),
                        coord_from_easy_units(x2, y2),
                        coord_from_easy_units(x1, y2),
                        coord_from_easy_units(x1, y1),
                    ],
                });
            }
            "CIRCLE" => {
                let layer_code = row_i32(row, 4, -1);
                let stroke = row_f64(row, 5, 6.0);
                let x = row_f64(row, 6, 0.0);
                let y = row_f64(row, 7, 0.0);
                let radius = row_f64(row, 8, 0.0).abs();
                if radius <= 0.000_001 {
                    continue;
                }
                if is_component_body_layer(layer_code) {
                    body_bounds.update_span(x - radius, x + radius, y - radius, y + radius);
                    continue;
                }
                if !is_overlay_layer(layer_code) {
                    continue;
                }
                bounds.update_span(x - radius, x + radius, y - radius, y + radius);
                overlay_circles.push(CircleRaw {
                    layer_code,
                    width: stroke,
                    cx: x,
                    cy: y,
                    radius,
                });
            }
            "ARC" => {
                let layer_code = row_i32(row, 4, -1);
                let stroke = row_f64(row, 5, 6.0);
                let x = row_f64(row, 6, 0.0);
                let y = row_f64(row, 7, 0.0);
                let radius = row_f64(row, 8, 0.0).abs();
                if radius <= 0.000_001 {
                    continue;
                }
                if is_component_body_layer(layer_code) {
                    body_bounds.update_span(x - radius, x + radius, y - radius, y + radius);
                    continue;
                }
                if !is_overlay_layer(layer_code) {
                    continue;
                }
                bounds.update_span(x - radius, x + radius, y - radius, y + radius);
                overlay_arcs.push(ArcRaw {
                    layer_code,
                    width: stroke,
                    cx: x,
                    cy: y,
                    radius,
                    start_angle: normalize_angle(row_f64(row, 9, 0.0)),
                    end_angle: normalize_angle(row_f64(row, 10, 0.0)),
                });
            }
            _ => {}
        }
    }

    let document_circles: Vec<CircleRaw> = overlay_circles
        .iter()
        .copied()
        .filter(|circle| circle.layer_code == 13)
        .collect();
    let component_height_mm =
        resolve_component_height_mm(payload, component_name, model_3d.as_ref());
    let mut component = PcbComponent {
        name: component_name.to_string(),
        description: resolve_footprint_description(payload, component_name),
        height_raw: raw_from_mm(component_height_mm),
        pads: Vec::new(),
        arcs: Vec::new(),
        tracks: Vec::new(),
        regions: Vec::new(),
        bodies: Vec::new(),
        extended_primitive_information: Vec::new(),
    };

    let mut pad_shape_regions = Vec::new();
    let mut custom_mask_regions = Vec::new();

    for pad_raw in pads {
        let hole_mm = easy_units_to_mm(pad_raw.hole);
        let is_custom_poly = hole_mm <= 0.000_001
            && pad_raw.shape.eq_ignore_ascii_case("POLY")
            && pad_raw.polygon_points.is_some();
        let custom_pad_parts = if is_custom_poly {
            capsule_tail_pad_parts(&pad_raw)
                .map(Vec::from)
                .or_else(|| polygon_pad_parts(&pad_raw))
        } else {
            None
        };
        let (shape, width, height, rotation) = if is_custom_poly {
            (
                PAD_SHAPE_ROUND,
                CUSTOM_PAD_HOTSPOT_UNITS,
                CUSTOM_PAD_HOTSPOT_UNITS,
                0.0,
            )
        } else {
            (
                map_pad_shape(&pad_raw.shape, pad_raw.width, pad_raw.height),
                pad_raw.width,
                pad_raw.height,
                normalize_symmetric_angle(pad_raw.rotation),
            )
        };
        if let Some(parts) = &custom_pad_parts {
            let mask_expansion_raw = raw_from_mils(
                pad_raw
                    .custom_mask_expansion_units
                    .unwrap_or(DEFAULT_PAD_SOLDER_MASK_EXPANSION_MIL),
            );
            for part in parts {
                push_pad(
                    &mut component,
                    &pad_raw,
                    part.x,
                    part.y,
                    part.width,
                    part.height,
                    0.0,
                    part.shape,
                    mask_expansion_raw,
                );
                if let Some(pad) = component.pads.last_mut() {
                    pad.corner_radius_percentage = part.corner_radius_percentage;
                }
            }
        } else {
            push_pad(
                &mut component,
                &pad_raw,
                pad_raw.x,
                pad_raw.y,
                width,
                height,
                rotation,
                shape,
                if is_custom_poly {
                    0
                } else {
                    raw_from_mils(DEFAULT_PAD_SOLDER_MASK_EXPANSION_MIL)
                },
            );
        }

        if let Some(region_outline) = pad_outline_region(&pad_raw) {
            if custom_pad_parts.is_some() {
                // The connected pads own both copper and mask. Adding an
                // overlapping copper Region here would create a No Net object.
            } else if is_custom_poly {
                pad_shape_regions.push(PcbRegion {
                    layer: LAYER_MECHANICAL_9,
                    outline: region_outline.clone(),
                    kind: 0,
                    net: None,
                    unique_id: None,
                    name: Some(" ".to_string()),
                    is_locked: false,
                    is_tenting_top: false,
                    is_tenting_bottom: false,
                    is_keepout: false,
                    additional_params: pad_shape_region_params("MECHANICAL9"),
                });
                for (mask_layer, v7_layer_name) in
                    solder_mask_region_layers(pad_raw.layer_code, hole_mm)
                {
                    custom_mask_regions.push(PcbRegion {
                        layer: mask_layer,
                        outline: region_outline.clone(),
                        kind: 0,
                        net: None,
                        unique_id: None,
                        name: Some(" ".to_string()),
                        is_locked: false,
                        is_tenting_top: false,
                        is_tenting_bottom: false,
                        is_keepout: false,
                        additional_params: pad_shape_region_params(v7_layer_name),
                    });
                }
            } else {
                pad_shape_regions.push(PcbRegion {
                    layer: LAYER_MECHANICAL_9,
                    outline: region_outline,
                    kind: 0,
                    net: None,
                    unique_id: None,
                    name: Some(" ".to_string()),
                    is_locked: false,
                    is_tenting_top: false,
                    is_tenting_bottom: false,
                    is_keepout: false,
                    additional_params: pad_shape_region_params("MECHANICAL9"),
                });
            }
        }
    }

    for circle in multilayer_fill_circles {
        if has_matching_circle_marker(circle, &document_circles) {
            push_alignment_hole(&mut component, circle);
        } else {
            component.regions.push(PcbRegion {
                layer: map_graphic_layer(circle.layer_code),
                outline: circle_region(circle.cx, circle.cy, circle.radius),
                kind: 0,
                net: None,
                unique_id: None,
                name: None,
                is_locked: false,
                is_tenting_top: false,
                is_tenting_bottom: false,
                is_keepout: false,
                additional_params: Vec::new(),
            });
        }
    }

    for poly in overlay_polys {
        let width_raw = resolve_graphic_width_raw(poly.width);
        for points in poly.points.windows(2) {
            component.tracks.push(PcbTrack {
                layer: map_graphic_layer(poly.layer_code),
                start: points[0],
                end: points[1],
                width_raw,
                is_locked: false,
                is_tenting_top: false,
                is_tenting_bottom: false,
                is_keepout: false,
                net_index: 0,
                component_index: 0,
            });
        }
    }
    for circle in overlay_circles {
        component.arcs.push(PcbArc {
            layer: map_graphic_layer(circle.layer_code),
            center: coord_from_easy_units(circle.cx, circle.cy),
            radius_raw: raw_from_easy_units(circle.radius),
            start_angle: 0.0,
            end_angle: 360.0,
            width_raw: resolve_graphic_width_raw(circle.width),
            is_locked: false,
            is_tenting_top: false,
            is_tenting_bottom: false,
            is_keepout: false,
        });
    }
    for arc in overlay_arcs {
        component.arcs.push(PcbArc {
            layer: map_graphic_layer(arc.layer_code),
            center: coord_from_easy_units(arc.cx, arc.cy),
            radius_raw: raw_from_easy_units(arc.radius),
            start_angle: arc.start_angle,
            end_angle: arc.end_angle,
            width_raw: resolve_graphic_width_raw(arc.width),
            is_locked: false,
            is_tenting_top: false,
            is_tenting_bottom: false,
            is_keepout: false,
        });
    }
    for region in overlay_regions {
        if region.points.len() >= 3 {
            component.regions.push(PcbRegion {
                layer: map_graphic_layer(region.layer_code),
                outline: region.points,
                kind: 0,
                net: None,
                unique_id: None,
                name: None,
                is_locked: false,
                is_tenting_top: false,
                is_tenting_bottom: false,
                is_keepout: false,
                additional_params: Vec::new(),
            });
        }
    }
    component.regions.extend(pad_shape_regions);
    component.regions.extend(custom_mask_regions);

    let mut library = PcbLibrary::default();
    let body_extents = body_bounds.finish().or_else(|| bounds.finish());
    if let (Some(step_data), Some(extents)) =
        (step_bytes.filter(|bytes| !bytes.is_empty()), body_extents)
    {
        // Source-only EasyEDA exports often omit result.model_3d even though the
        // caller downloaded and supplied the matching STEP file. The STEP file
        // is authoritative in that workflow, so embed it with neutral transforms
        // instead of silently producing a PcbLib with an empty Models storage.
        let model_key = model_3d
            .as_ref()
            .map(|model| model.uri.as_str())
            .unwrap_or("embedded-step");
        let model_title = model_3d
            .as_ref()
            .map(|model| model.title.as_str())
            .filter(|title| !title.trim().is_empty())
            .unwrap_or(component_name);
        let (rotation_x, rotation_y, rotation_z, offset_x, offset_y, offset_z) = model_3d
            .as_ref()
            .map(|model| {
                (
                    model.rotation_x,
                    model.rotation_y,
                    model.rotation_z,
                    model.offset_x_mil,
                    model.offset_y_mil,
                    model.offset_z_mil,
                )
            })
            .unwrap_or((0.0, 0.0, 0.0, 0.0, 0.0, 0.0));
        // EasyEDA applies the angles in Z -> X -> Y order, while Altium's
        // generic STEP body evaluates its Rotation X/Y/Z fields in X -> Y -> Z
        // order. Copying the three angle values verbatim is only correct when
        // at most one axis is non-zero. Convert through a rotation matrix so
        // mixed-axis models (notably board-edge RF connectors) keep the same
        // physical orientation as the EasyEDA source.
        let (altium_rotation_x, altium_rotation_y, altium_rotation_z) =
            easyeda_zxy_to_altium_xyz(rotation_x, rotation_y, rotation_z);
        // EasyEDA Pro defines the model transform as:
        // OFFSET * ROT(ZXY) * SCALE * ORIGIN, where ORIGIN translates the raw
        // STEP by (-centre_x, -centre_y, -minimum_z). Altium stores the raw STEP,
        // rotations and translation separately, so fold that origin translation
        // into MODEL.2D.X/Y and MODEL.3D.DZ. Using the rotated bounds centre or
        // rotated lower plane is incorrect for edge-mounted parts that are meant
        // to straddle the PCB (for example top+bottom SMD coax connectors).
        let validated_origin = model_3d
            .as_ref()
            .and_then(|model| validated_step_origin_mil(step_data, model));
        let (altium_offset_x, altium_offset_y, altium_offset_z_raw) =
            if let Some((origin_x_mil, origin_y_mil, origin_z_mil)) = validated_origin {
                let (rotated_origin_x, rotated_origin_y, rotated_origin_z) = rotate_step_point_zxy(
                    origin_x_mil,
                    origin_y_mil,
                    origin_z_mil,
                    rotation_x,
                    rotation_y,
                    rotation_z,
                );
                (
                    offset_x - rotated_origin_x,
                    offset_y - rotated_origin_y,
                    offset_z - rotated_origin_z,
                )
            } else {
                // Preserve compatibility for malformed or synthetic STEP data
                // whose source bounds cannot be validated against the JLC span.
                let fallback_z =
                    rotated_step_min_z_mil(step_data, rotation_x, rotation_y, rotation_z)
                        .map(|minimum_z_mil| offset_z - minimum_z_mil)
                        .unwrap_or(-offset_z);
                (offset_x, offset_y, fallback_z)
            };
        let altium_offset_z = if altium_offset_z_raw.abs() <= 0.001 {
            0.0
        } else {
            altium_offset_z_raw
        };
        // Altium caches embedded STEP definitions by MODELID for the lifetime
        // of the process. Include the effective placement transform in the ID;
        // otherwise a corrected library can keep displaying the old orientation
        // until Altium is restarted even though the PcbLib fields changed.
        let model_id = stable_guid(&format!(
            "{}|{}|{:.9}|{:.9}|{:.9}|{:.9}|{:.9}|{:.9}",
            component_name,
            model_key,
            altium_rotation_x,
            altium_rotation_y,
            altium_rotation_z,
            altium_offset_x,
            altium_offset_y,
            altium_offset_z,
        ));
        let model_name = choose_step_model_name(component_name, model_title);
        component.bodies.push(PcbComponentBody {
            layer_name: "MECHANICAL1".to_string(),
            name: "__LCEDA_BODY__".to_string(),
            kind: 0,
            subpoly_index: -1,
            union_index: 0,
            arc_resolution_raw: raw_from_mils(0.5),
            is_shape_based: false,
            cavity_height_raw: 0,
            standoff_height_raw: 0,
            overall_height_raw: raw_from_mm(component_height_mm.max(MIN_COMPONENT_BODY_HEIGHT_MM)),
            body_color_3d: 0x808080,
            body_opacity_3d: 1.0,
            body_projection: 0,
            model_id: model_id.clone(),
            model_embed: true,
            model_2d_location: CoordPoint::new(
                raw_from_mils(altium_offset_x),
                raw_from_mils(altium_offset_y),
            ),
            model_2d_rotation: 0.0,
            model_3d_rot_x: altium_rotation_x,
            model_3d_rot_y: altium_rotation_y,
            model_3d_rot_z: altium_rotation_z,
            model_3d_dz_raw: raw_from_mils(altium_offset_z),
            model_checksum: 0,
            model_name: model_name.clone(),
            model_type: 1,
            model_source: "Undefined".to_string(),
            identifier: None,
            texture: String::new(),
            outline: component_body_outline(extents),
            is_locked: false,
            is_tenting_top: false,
            is_tenting_bottom: false,
            is_keepout: false,
        });
        library.models.push(PcbModel {
            id: model_id,
            name: model_name,
            is_embedded: true,
            model_source: "Undefined".to_string(),
            rotation_x: altium_rotation_x,
            rotation_y: altium_rotation_y,
            rotation_z: altium_rotation_z,
            dz_raw: raw_from_mils(altium_offset_z),
            checksum: 0,
            step_data: step_data.to_vec(),
        });
    }
    library.components.push(component);
    Ok(library)
}

fn push_pad(
    component: &mut PcbComponent,
    pad_raw: &PadRaw,
    x: f64,
    y: f64,
    width: f64,
    height: f64,
    rotation: f64,
    shape: u8,
    solder_mask_expansion_raw: i32,
) {
    let hole_mm = easy_units_to_mm(pad_raw.hole);
    let layer = map_pad_layer(pad_raw.layer_code, hole_mm);
    let hole_type = map_pad_hole_type(&pad_raw.hole_shape);
    let hole_slot_length_raw = raw_from_mm(easy_units_to_mm(pad_raw.hole_slot));
    let hole_rotation = if hole_type == PAD_HOLE_SLOT {
        slot_hole_rotation(pad_raw.drill_direction)
    } else {
        rotation
    };
    component.pads.push(PcbPad {
        designator: pad_raw.designator.clone(),
        location: coord_from_easy_units(x, y),
        size_top: size_from_easy_units(width, height),
        size_middle: size_from_easy_units(width, height),
        size_bottom: size_from_easy_units(width, height),
        hole_size_raw: raw_from_mm(hole_mm),
        shape_top: shape,
        shape_middle: shape,
        shape_bottom: shape,
        rotation: normalize_angle(rotation),
        is_plated: layer == LAYER_MULTI
            && hole_mm > 0.000_001
            && !pad_raw.designator.trim().is_empty(),
        layer,
        is_locked: false,
        is_tenting_top: false,
        is_tenting_bottom: false,
        is_keepout: false,
        mode: 0,
        power_plane_connect_style: 0,
        relief_air_gap_raw: 0,
        relief_conductor_width_raw: raw_from_mils(10.0),
        relief_entries: 4,
        power_plane_clearance_raw: raw_from_mils(10.0),
        power_plane_relief_expansion_raw: raw_from_mils(20.0),
        paste_mask_expansion_raw: 0,
        solder_mask_expansion_raw,
        drill_type: 0,
        jumper_id: 0,
        hole_type,
        hole_slot_length_raw,
        hole_rotation,
        corner_radius_percentage: pad_corner_radius_percentage(&pad_raw.shape),
    });
}

fn parse_easyeda_rows(payload: &Value) -> Result<Vec<Vec<Value>>> {
    let data_str = nested_string(payload, &["result", "dataStr"])
        .or_else(|| nested_string(payload, &["dataStr"]))
        .ok_or_else(|| AppError::InvalidResponse("footprint payload has no dataStr".to_string()))?;
    let mut rows = Vec::new();
    for (line_index, line) in data_str.lines().enumerate() {
        let trimmed = line.trim().trim_start_matches('\u{feff}');
        if trimmed.is_empty() {
            continue;
        }
        let row_value: Value = serde_json::from_str(trimmed).map_err(|err| {
            AppError::InvalidResponse(format!(
                "invalid EasyEDA dataStr row {}: {err}",
                line_index + 1
            ))
        })?;
        if let Value::Array(row) = row_value {
            rows.push(row);
        }
    }
    Ok(rows)
}

fn parse_footprint_3d_model(payload: &Value) -> Option<Model3dRaw> {
    let model = payload.get("result")?.get("model_3d")?;
    let uri = model.get("uri")?.as_str()?.trim();
    if uri.is_empty() {
        return None;
    }
    let title = model
        .get("title")
        .and_then(Value::as_str)
        .unwrap_or_default()
        .to_string();
    let transform = model
        .get("transform")
        .and_then(Value::as_str)
        .unwrap_or_default();
    let mut result = Model3dRaw {
        title,
        uri: uri.to_string(),
        height_mm: try_parse_height_from_model_title(
            model
                .get("title")
                .and_then(Value::as_str)
                .unwrap_or_default(),
        ),
        span_x_mil: 0.0,
        span_y_mil: 0.0,
        rotation_x: 0.0,
        rotation_y: 0.0,
        rotation_z: 0.0,
        offset_x_mil: 0.0,
        offset_y_mil: 0.0,
        offset_z_mil: 0.0,
    };
    let parts: Vec<&str> = transform
        .split(',')
        .map(str::trim)
        .filter(|part| !part.is_empty())
        .collect();
    if parts.len() >= 6 {
        // EasyEDA Pro's transform is model-span XYZ, rotation ZXY, then
        // placement offset XYZ in mil. Rotation index 3 is the board-plane
        // angle; interpreting it as X is what turns TSSOP models 90 degrees
        // away from their copper pads in Altium.
        result.span_x_mil = parts[0].parse().unwrap_or(0.0);
        result.span_y_mil = parts[1].parse().unwrap_or(0.0);
        result.rotation_z = parts[3].parse().unwrap_or(0.0);
        result.rotation_x = parts[4].parse().unwrap_or(0.0);
        result.rotation_y = parts[5].parse().unwrap_or(0.0);
    }
    if parts.len() >= 9 {
        result.offset_x_mil = parts[6].parse().unwrap_or(0.0);
        result.offset_y_mil = parts[7].parse().unwrap_or(0.0);
        result.offset_z_mil = parts[8].parse().unwrap_or(0.0);
    }
    Some(result)
}

fn validated_step_origin_mil(step_data: &[u8], model: &Model3dRaw) -> Option<(f64, f64, f64)> {
    let bounds = parse_step_cartesian_bounds_mm(step_data)?;
    let expected_width_mm = model.span_x_mil.abs() * FOOTPRINT_UNIT_TO_MM;
    let expected_height_mm = model.span_y_mil.abs() * FOOTPRINT_UNIT_TO_MM;
    if expected_width_mm <= 0.0 || expected_height_mm <= 0.0 {
        return None;
    }

    let width_tolerance = (expected_width_mm * 0.02).max(0.05);
    let height_tolerance = (expected_height_mm * 0.02).max(0.05);
    if (bounds.width_mm() - expected_width_mm).abs() > width_tolerance
        || (bounds.height_mm() - expected_height_mm).abs() > height_tolerance
    {
        return None;
    }

    Some((
        bounds.center_x_mm() / FOOTPRINT_UNIT_TO_MM,
        bounds.center_y_mm() / FOOTPRINT_UNIT_TO_MM,
        bounds.minimum_z_mm() / FOOTPRINT_UNIT_TO_MM,
    ))
}

fn rotate_step_point_zxy(
    x: f64,
    y: f64,
    z: f64,
    rotation_x_degrees: f64,
    rotation_y_degrees: f64,
    rotation_z_degrees: f64,
) -> (f64, f64, f64) {
    let (sin_z, cos_z) = normalize_angle(rotation_z_degrees).to_radians().sin_cos();
    let (sin_x, cos_x) = normalize_angle(rotation_x_degrees).to_radians().sin_cos();
    let (sin_y, cos_y) = normalize_angle(rotation_y_degrees).to_radians().sin_cos();

    let rotated_z_x = x * cos_z - y * sin_z;
    let rotated_z_y = x * sin_z + y * cos_z;
    let rotated_z_z = z;
    let rotated_x_x = rotated_z_x;
    let rotated_x_y = rotated_z_y * cos_x - rotated_z_z * sin_x;
    let rotated_x_z = rotated_z_y * sin_x + rotated_z_z * cos_x;
    (
        rotated_x_x * cos_y + rotated_x_z * sin_y,
        rotated_x_y,
        -rotated_x_x * sin_y + rotated_x_z * cos_y,
    )
}

fn easyeda_zxy_to_altium_xyz(
    rotation_x_degrees: f64,
    rotation_y_degrees: f64,
    rotation_z_degrees: f64,
) -> (f64, f64, f64) {
    let (sin_z, cos_z) = normalize_angle(rotation_z_degrees).to_radians().sin_cos();
    let (sin_x, cos_x) = normalize_angle(rotation_x_degrees).to_radians().sin_cos();
    let (sin_y, cos_y) = normalize_angle(rotation_y_degrees).to_radians().sin_cos();

    // EasyEDA matrix: Ry * Rx * Rz (column vectors).
    let m00 = cos_y * cos_z + sin_y * sin_x * sin_z;
    let m01 = -cos_y * sin_z + sin_y * sin_x * cos_z;
    let m10 = cos_x * sin_z;
    let m11 = cos_x * cos_z;
    let m20 = -sin_y * cos_z + cos_y * sin_x * sin_z;
    let m21 = sin_y * sin_z + cos_y * sin_x * cos_z;
    let m22 = cos_y * cos_x;

    // Decompose as Altium's Rz * Ry * Rx matrix. At the +/-90-degree
    // singularity, choose X=0 and solve Z; this yields stable, minimal fields
    // such as (0, 270, 180) for C496550 instead of an equivalent noisy triple.
    let clamped = (-m20).clamp(-1.0, 1.0);
    let altium_y = clamped.asin();
    let cos_altium_y = altium_y.cos();
    let (altium_x, altium_z) = if cos_altium_y.abs() > 1.0e-10 {
        (m21.atan2(m22), m10.atan2(m00))
    } else {
        (0.0, (-m01).atan2(m11))
    };

    let to_degrees = 180.0 / std::f64::consts::PI;
    (
        normalize_angle(altium_x * to_degrees),
        normalize_angle(altium_y * to_degrees),
        normalize_angle(altium_z * to_degrees),
    )
}

fn rotated_step_min_z_mil(
    step_data: &[u8],
    rotation_x_degrees: f64,
    rotation_y_degrees: f64,
    rotation_z_degrees: f64,
) -> Option<f64> {
    let points = parse_step_vertex_points_mm(step_data)?;
    let mut minimum_z = f64::INFINITY;

    for (x, y, z) in points {
        let (_, _, rotated_z) = rotate_step_point_zxy(
            x,
            y,
            z,
            rotation_x_degrees,
            rotation_y_degrees,
            rotation_z_degrees,
        );
        minimum_z = minimum_z.min(rotated_z);
    }

    minimum_z
        .is_finite()
        .then_some(minimum_z / FOOTPRINT_UNIT_TO_MM)
}

fn parse_step_cartesian_bounds_mm(step_data: &[u8]) -> Option<StepPlanarBounds> {
    let points = parse_step_vertex_points_mm(step_data)?;
    let mut bounds = StepPlanarBounds::default();
    for (x, y, z) in points {
        bounds.include(x, y, z);
    }

    bounds.is_valid().then_some(bounds)
}

fn parse_step_vertex_points_mm(step_data: &[u8]) -> Option<Vec<(f64, f64, f64)>> {
    let text = String::from_utf8_lossy(step_data);
    let mut points = HashMap::new();
    for entity in text.split(';') {
        if !entity.contains("CARTESIAN_POINT") {
            continue;
        }
        let Some(entity_id) = parse_step_entity_id(entity) else {
            continue;
        };
        let Some(tuple_start) = entity.rfind('(') else {
            continue;
        };
        let Some(tuple_end) = entity[tuple_start + 1..].find(')') else {
            continue;
        };
        let values = entity[tuple_start + 1..tuple_start + 1 + tuple_end]
            .split(',')
            .map(str::trim)
            .filter_map(|value| value.parse::<f64>().ok())
            .collect::<Vec<_>>();
        if values.len() >= 3
            && values[0].is_finite()
            && values[1].is_finite()
            && values[2].is_finite()
        {
            points.insert(entity_id, (values[0], values[1], values[2]));
        }
    }

    let mut vertices = Vec::new();
    for entity in text.split(';') {
        if !entity.contains("VERTEX_POINT") {
            continue;
        }
        let Some(reference_start) = entity.rfind('#') else {
            continue;
        };
        let reference = entity[reference_start + 1..]
            .chars()
            .take_while(char::is_ascii_digit)
            .collect::<String>();
        if let Ok(point_id) = reference.parse::<usize>()
            && let Some(&point) = points.get(&point_id)
        {
            vertices.push(point);
        }
    }

    (!vertices.is_empty()).then_some(vertices)
}

fn parse_step_entity_id(entity: &str) -> Option<usize> {
    entity
        .split_once('=')?
        .0
        .trim()
        .strip_prefix('#')?
        .trim()
        .parse()
        .ok()
}

fn resolve_component_height_mm(
    payload: &Value,
    component_name: &str,
    model_3d: Option<&Model3dRaw>,
) -> f64 {
    if let Some(height) = model_3d
        .and_then(|model| model.height_mm)
        .filter(|height| *height > 0.000_001)
    {
        return height;
    }

    for candidate in [
        nested_string(payload, &["result", "display_title"]),
        nested_string(payload, &["result", "title"]),
        nested_string(payload, &["result", "package"]),
        Some(component_name.to_string()),
    ]
    .into_iter()
    .flatten()
    {
        if let Some(height) = try_parse_height_from_model_title(&candidate) {
            return height;
        }
        if let Some(height) = guess_package_family_height_mm(&candidate) {
            return height;
        }
    }

    1.0
}

fn resolve_footprint_description(payload: &Value, component_name: &str) -> String {
    let preferred = nested_string(payload, &["result", "description"])
        .or_else(|| nested_string(payload, &["description"]))
        .and_then(|text| normalize_footprint_description(&text));

    preferred
        .or_else(|| nested_string(payload, &["result", "display_title"]))
        .or_else(|| nested_string(payload, &["display_title"]))
        .or_else(|| nested_string(payload, &["result", "package"]))
        .or_else(|| nested_string(payload, &["package"]))
        .filter(|text| !text.trim().is_empty())
        .unwrap_or_else(|| format!("Generated from EasyEDA footprint ({component_name})"))
}

fn normalize_footprint_description(text: &str) -> Option<String> {
    let parts: Vec<String> = text
        .split(';')
        .map(str::trim)
        .filter(|part| !part.is_empty())
        .map(ToOwned::to_owned)
        .collect();
    if parts.is_empty() {
        None
    } else {
        Some(parts.join("; "))
    }
}

fn try_parse_height_from_model_title(title: &str) -> Option<f64> {
    let normalized = title.trim().to_ascii_uppercase();
    let mut index = normalized.find("-H").or_else(|| normalized.find("_H"))? + 2;
    let start = index;
    let bytes = normalized.as_bytes();
    while index < bytes.len() && (bytes[index].is_ascii_digit() || bytes[index] == b'.') {
        index += 1;
    }
    (index > start)
        .then(|| normalized[start..index].parse().ok())
        .flatten()
}

fn guess_package_family_height_mm(text: &str) -> Option<f64> {
    let normalized = text.trim().to_ascii_uppercase();
    if normalized.contains("QFN") || normalized.contains("DFN") || normalized.contains("LGA") {
        Some(1.0)
    } else if normalized.contains("BGA") {
        Some(1.2)
    } else if normalized.contains("QFP")
        || normalized.contains("TQFP")
        || normalized.contains("LQFP")
    {
        Some(1.4)
    } else if normalized.contains("SOIC")
        || normalized.contains("SOP")
        || normalized.contains("SSOP")
        || normalized.contains("TSSOP")
        || normalized.contains("MSOP")
    {
        Some(1.6)
    } else if normalized.contains("SOT") {
        Some(1.6)
    } else if normalized.contains("DIP") {
        Some(4.0)
    } else {
        None
    }
}

fn component_body_outline(extents: Extents) -> Vec<CoordPoint> {
    vec![
        coord_from_easy_units(extents.min_x, extents.min_y),
        coord_from_easy_units(extents.max_x, extents.min_y),
        coord_from_easy_units(extents.max_x, extents.max_y),
        coord_from_easy_units(extents.min_x, extents.max_y),
    ]
}

fn choose_step_model_name(component_name: &str, title: &str) -> String {
    let base = if title.trim().is_empty() {
        component_name
    } else {
        title.trim()
    };
    let mut sanitized = sanitize_filename(base);
    if !sanitized.to_ascii_lowercase().ends_with(".step")
        && !sanitized.to_ascii_lowercase().ends_with(".stp")
    {
        sanitized.push_str(".step");
    }
    sanitized
}

fn is_overlay_layer(layer_code: i32) -> bool {
    matches!(layer_code, 3 | 4 | 12 | 13)
}

fn is_component_body_layer(layer_code: i32) -> bool {
    matches!(layer_code, 48 | 99)
}

fn map_graphic_layer(layer_code: i32) -> u8 {
    match layer_code {
        1 => LAYER_TOP,
        2 => LAYER_BOTTOM,
        3 => LAYER_TOP_OVERLAY,
        4 => LAYER_BOTTOM_OVERLAY,
        5 => crate::pcblib::LAYER_TOP_SOLDER,
        6 => crate::pcblib::LAYER_BOTTOM_SOLDER,
        7 => crate::pcblib::LAYER_TOP_PASTE,
        8 => crate::pcblib::LAYER_BOTTOM_PASTE,
        11 | 48 => LAYER_MECHANICAL_1,
        13 => LAYER_MECHANICAL_2,
        // EasyEDA Pro layer 49 is its internal component/pin-1 marking layer.
        // It is deliberately excluded from exported graphics, but keep a
        // non-overlay fallback here so a future caller cannot turn it into
        // fabrication silkscreen by accident.
        49 => LAYER_MECHANICAL_1,
        50 => LAYER_MECHANICAL_5,
        51 => LAYER_MECHANICAL_6,
        12 => LAYER_MULTI,
        _ => LAYER_TOP_OVERLAY,
    }
}

fn map_pad_layer(layer_code: i32, hole_mm: f64) -> u8 {
    if layer_code == 12 || hole_mm > 0.000_001 {
        LAYER_MULTI
    } else if layer_code == 2 {
        LAYER_BOTTOM
    } else {
        LAYER_TOP
    }
}

fn map_pad_hole_type(name: &str) -> u8 {
    let upper = name.trim().to_ascii_uppercase();
    if upper.contains("SLOT") {
        PAD_HOLE_SLOT
    } else if upper.contains("SQUARE") || upper.contains("RECT") {
        PAD_HOLE_SQUARE
    } else {
        PAD_HOLE_ROUND
    }
}

fn map_pad_shape(name: &str, width: f64, height: f64) -> u8 {
    let upper = name.trim().to_ascii_uppercase();
    if upper.contains("RECT") {
        PAD_SHAPE_RECTANGULAR
    } else if upper.contains("POLY") {
        PAD_SHAPE_RECTANGULAR
    } else if upper.contains("OCT") {
        PAD_SHAPE_OCTAGONAL
    } else if upper.contains("OVAL") {
        PAD_SHAPE_ROUNDED_RECTANGLE
    } else if (width - height).abs() < 0.000_001 {
        PAD_SHAPE_ROUND
    } else {
        PAD_SHAPE_ROUNDED_RECTANGLE
    }
}

fn pad_corner_radius_percentage(name: &str) -> u8 {
    if name.trim().to_ascii_uppercase().contains("OVAL") {
        100
    } else {
        DEFAULT_CORNER_RADIUS_PERCENTAGE
    }
}

fn easy_units_to_mm(value: f64) -> f64 {
    value * FOOTPRINT_UNIT_TO_MM
}
fn raw_from_easy_units(value: f64) -> i32 {
    (value * RAW_PER_MIL)
        .round()
        .clamp(i32::MIN as f64, i32::MAX as f64) as i32
}
fn raw_from_mils(value: f64) -> i32 {
    (value * RAW_PER_MIL)
        .round()
        .clamp(i32::MIN as f64, i32::MAX as f64) as i32
}
fn raw_from_mm(value: f64) -> i32 {
    raw_from_mils(value / FOOTPRINT_UNIT_TO_MM)
}
fn coord_from_easy_units(x: f64, y: f64) -> CoordPoint {
    CoordPoint::new(raw_from_easy_units(x), raw_from_easy_units(y))
}
fn size_from_easy_units(x: f64, y: f64) -> CoordPoint {
    CoordPoint::new(raw_from_easy_units(x), raw_from_easy_units(y))
}
fn raw_point_to_coord(point: RawPoint) -> CoordPoint {
    coord_from_easy_units(point.x, point.y)
}
fn resolve_graphic_width_raw(width: f64) -> i32 {
    let raw = raw_from_easy_units(width);
    if raw != 0 {
        raw
    } else {
        raw_from_mm(DEFAULT_GRAPHIC_WIDTH_MM)
    }
}
fn normalize_angle(value: f64) -> f64 {
    let mut angle = value % 360.0;
    if angle < 0.0 {
        angle += 360.0;
    }
    angle
}

fn parse_pad_hole(value: Option<&Value>) -> Option<(f64, f64, String)> {
    match value? {
        Value::Array(values) if values.len() >= 2 => {
            let shape = value_string(values.first()).unwrap_or_else(|| "ROUND".to_string());
            let first = value_f64(values.get(1))?.max(0.0);
            let second = value_f64(values.get(2)).unwrap_or(first).max(0.0);
            if first <= 0.0 && second <= 0.0 {
                return None;
            }
            if shape.trim().eq_ignore_ascii_case("SLOT") {
                Some((first.min(second), first.max(second), shape))
            } else {
                Some((first, second, shape))
            }
        }
        _ => value_f64(value)
            .filter(|dimension| *dimension > 0.0)
            .map(|dimension| (dimension, dimension, "ROUND".to_string())),
    }
}

fn push_alignment_hole(component: &mut PcbComponent, circle: CircleRaw) {
    let diameter = circle.radius * 2.0;
    let size = size_from_easy_units(diameter, diameter);
    component.pads.push(PcbPad {
        designator: String::new(),
        location: coord_from_easy_units(circle.cx, circle.cy),
        size_top: size,
        size_middle: size,
        size_bottom: size,
        hole_size_raw: raw_from_easy_units(diameter),
        shape_top: PAD_SHAPE_ROUND,
        shape_middle: PAD_SHAPE_ROUND,
        shape_bottom: PAD_SHAPE_ROUND,
        rotation: 0.0,
        is_plated: false,
        layer: LAYER_MULTI,
        is_locked: false,
        is_tenting_top: false,
        is_tenting_bottom: false,
        is_keepout: false,
        mode: 0,
        power_plane_connect_style: 0,
        relief_air_gap_raw: 0,
        relief_conductor_width_raw: raw_from_mils(10.0),
        relief_entries: 4,
        power_plane_clearance_raw: raw_from_mils(10.0),
        power_plane_relief_expansion_raw: raw_from_mils(20.0),
        paste_mask_expansion_raw: 0,
        solder_mask_expansion_raw: 0,
        drill_type: 0,
        jumper_id: 0,
        hole_type: PAD_HOLE_ROUND,
        hole_slot_length_raw: raw_from_easy_units(diameter),
        hole_rotation: 0.0,
        corner_radius_percentage: DEFAULT_CORNER_RADIUS_PERCENTAGE,
    });

    push_alignment_circle_tracks(component, LAYER_TOP_OVERLAY, circle);
    push_alignment_circle_tracks(component, LAYER_MECHANICAL_1, circle);
}

fn push_alignment_circle_tracks(component: &mut PcbComponent, layer: u8, circle: CircleRaw) {
    let points = circle_region(circle.cx, circle.cy, circle.radius);
    if points.len() < 2 {
        return;
    }
    let width_raw =
        resolve_graphic_width_raw(circle.width).max(raw_from_mm(DEFAULT_GRAPHIC_WIDTH_MM));
    for index in 0..points.len() {
        component.tracks.push(PcbTrack {
            layer,
            start: points[index],
            end: points[(index + 1) % points.len()],
            width_raw,
            is_locked: false,
            is_tenting_top: false,
            is_tenting_bottom: false,
            is_keepout: false,
            net_index: 0,
            component_index: 0,
        });
    }
}

fn slot_hole_rotation(drill_direction: f64) -> f64 {
    // EasyEDA Pro drillDirection is local to the pad (0 = X, 90 = Y).
    // Altium uses the same local basis: zero is horizontal and 90 is vertical.
    // Pad rotation is applied by AD separately and must not be added here.
    normalize_slot_angle(drill_direction)
}

fn normalize_symmetric_angle(value: f64) -> f64 {
    let angle = normalize_angle(value);
    if angle >= 180.0 { angle - 180.0 } else { angle }
}

fn normalize_slot_angle(value: f64) -> f64 {
    let angle = normalize_angle(value);
    if angle >= 180.0 { angle - 180.0 } else { angle }
}

fn row_f64(row: &[Value], index: usize, default: f64) -> f64 {
    value_f64(row.get(index)).unwrap_or(default)
}
fn row_i32(row: &[Value], index: usize, default: i32) -> i32 {
    value_f64(row.get(index))
        .map(|value| value.round() as i32)
        .unwrap_or(default)
}
fn row_string(row: &[Value], index: usize) -> String {
    value_string(row.get(index)).unwrap_or_default()
}
fn value_f64(value: Option<&Value>) -> Option<f64> {
    match value? {
        Value::Number(number) => number.as_f64(),
        Value::String(text) => text.trim().parse().ok(),
        Value::Bool(flag) => Some(if *flag { 1.0 } else { 0.0 }),
        _ => None,
    }
}
fn value_string(value: Option<&Value>) -> Option<String> {
    value.and_then(value_to_string)
}

fn try_parse_circle_shape(shape: &Value) -> Option<CircleShape> {
    let array = shape.as_array()?;
    if array.len() < 4 {
        return None;
    }
    if !value_string(array.first())
        .unwrap_or_default()
        .eq_ignore_ascii_case("CIRCLE")
    {
        return None;
    }
    let radius = value_f64(array.get(3))?.abs();
    (radius > 0.000_001).then(|| CircleShape {
        cx: value_f64(array.get(1)).unwrap_or(0.0),
        cy: value_f64(array.get(2)).unwrap_or(0.0),
        radius,
    })
}

fn fill_shape_values(shape_value: &Value) -> Vec<&Value> {
    let Some(array) = shape_value.as_array() else {
        return Vec::new();
    };
    if array.first().and_then(Value::as_array).is_some() {
        array.iter().collect()
    } else {
        vec![shape_value]
    }
}

fn has_matching_circle_marker(circle: CircleRaw, markers: &[CircleRaw]) -> bool {
    markers.iter().any(|marker| {
        (marker.cx - circle.cx).abs() < 0.001
            && (marker.cy - circle.cy).abs() < 0.001
            && marker.radius > 0.0
            && marker.radius <= circle.radius
    })
}

fn add_raw_point(points: &mut Vec<RawPoint>, x: f64, y: f64) {
    if let Some(last) = points.last() {
        if (last.x - x).abs() < 1e-9 && (last.y - y).abs() < 1e-9 {
            return;
        }
    }
    points.push(RawPoint { x, y });
}

fn add_axis_aligned_rect_points(
    points: &mut Vec<RawPoint>,
    x: f64,
    y: f64,
    width: f64,
    height: f64,
    radius: f64,
) {
    let x2 = x + width;
    let y2 = y - height;
    let left = x.min(x2);
    let right = x.max(x2);
    let top = y.max(y2);
    let bottom = y.min(y2);
    let radius = radius
        .abs()
        .min((right - left).abs() / 2.0)
        .min((top - bottom).abs() / 2.0);

    if radius <= 1e-9 {
        add_raw_point(points, left, top);
        add_raw_point(points, right, top);
        add_raw_point(points, right, bottom);
        add_raw_point(points, left, bottom);
        add_raw_point(points, left, top);
        return;
    }

    const CORNER_SEGMENTS: usize = 6;
    add_raw_point(points, left + radius, top);
    add_raw_point(points, right - radius, top);
    append_corner_arc(
        points,
        right - radius,
        top - radius,
        radius,
        90.0,
        0.0,
        CORNER_SEGMENTS,
    );
    add_raw_point(points, right, bottom + radius);
    append_corner_arc(
        points,
        right - radius,
        bottom + radius,
        radius,
        0.0,
        -90.0,
        CORNER_SEGMENTS,
    );
    add_raw_point(points, left + radius, bottom);
    append_corner_arc(
        points,
        left + radius,
        bottom + radius,
        radius,
        -90.0,
        -180.0,
        CORNER_SEGMENTS,
    );
    add_raw_point(points, left, top - radius);
    append_corner_arc(
        points,
        left + radius,
        top - radius,
        radius,
        180.0,
        90.0,
        CORNER_SEGMENTS,
    );
    add_raw_point(points, left + radius, top);
}

fn append_corner_arc(
    points: &mut Vec<RawPoint>,
    center_x: f64,
    center_y: f64,
    radius: f64,
    start_degrees: f64,
    end_degrees: f64,
    segments: usize,
) {
    for step in 1..=segments {
        let t = step as f64 / segments as f64;
        let angle = (start_degrees + (end_degrees - start_degrees) * t).to_radians();
        add_raw_point(
            points,
            center_x + radius * angle.cos(),
            center_y + radius * angle.sin(),
        );
    }
}

fn append_path_arc_points(points: &mut Vec<RawPoint>, sweep_degrees: f64, end_x: f64, end_y: f64) {
    let Some(start) = points.last().copied() else {
        add_raw_point(points, end_x, end_y);
        return;
    };

    let sweep_abs = sweep_degrees.abs();
    let dx = end_x - start.x;
    let dy = end_y - start.y;
    let chord = dx.hypot(dy);
    if chord <= 1e-9 || sweep_abs <= 1e-9 {
        add_raw_point(points, end_x, end_y);
        return;
    }

    let half_sweep = sweep_degrees.to_radians() / 2.0;
    let sin_half = half_sweep.sin();
    let tan_half = half_sweep.tan();
    if sin_half.abs() <= 1e-9 || tan_half.abs() <= 1e-9 {
        add_raw_point(points, end_x, end_y);
        return;
    }

    let radius = chord / (2.0 * sin_half.abs());
    // The sign of tan(sweep / 2) selects the correct side of the chord for
    // major arcs. Dropping it mirrors the centre of arcs over 180 degrees;
    // near-full circular silkscreen paths then move by roughly one diameter.
    let center_distance = chord / (2.0 * tan_half);
    let mid_x = (start.x + end_x) / 2.0;
    let mid_y = (start.y + end_y) / 2.0;
    let unit_x = dx / chord;
    let unit_y = dy / chord;
    let left_x = -unit_y;
    let left_y = unit_x;
    let center_x = mid_x + left_x * center_distance;
    let center_y = mid_y + left_y * center_distance;
    let start_angle = (start.y - center_y).atan2(start.x - center_x);
    let segments = ((sweep_abs / PATH_ARC_SEGMENT_DEGREES).ceil() as usize).max(1);

    for step in 1..=segments {
        let t = step as f64 / segments as f64;
        let angle = start_angle + sweep_degrees.to_radians() * t;
        add_raw_point(
            points,
            center_x + radius * angle.cos(),
            center_y + radius * angle.sin(),
        );
    }

    if let Some(last) = points.last_mut() {
        last.x = end_x;
        last.y = end_y;
    }
}

fn parse_path_raw_points(shape: &Value) -> Vec<RawPoint> {
    let Some(array) = shape.as_array() else {
        return Vec::new();
    };
    if value_string(array.first())
        .unwrap_or_default()
        .eq_ignore_ascii_case("CIRCLE")
    {
        return Vec::new();
    }
    let mut points = Vec::new();
    let mut i = 0usize;
    while i < array.len() {
        if let Some(token) = array[i].as_str() {
            let command = token.trim().to_ascii_uppercase();
            i += 1;
            if command == "L" {
                while i + 1 < array.len() {
                    let Some(x) = value_f64(array.get(i)) else {
                        break;
                    };
                    let Some(y) = value_f64(array.get(i + 1)) else {
                        break;
                    };
                    add_raw_point(&mut points, x, y);
                    i += 2;
                }
            } else if command == "R" {
                let Some(x) = value_f64(array.get(i)) else {
                    continue;
                };
                let Some(y) = value_f64(array.get(i + 1)) else {
                    continue;
                };
                let Some(width) = value_f64(array.get(i + 2)) else {
                    continue;
                };
                let Some(height) = value_f64(array.get(i + 3)) else {
                    continue;
                };
                let radius = value_f64(array.get(i + 4)).unwrap_or(0.0);
                add_axis_aligned_rect_points(&mut points, x, y, width, height, radius);
                i += 5;
            } else if command == "ARC" || command == "A" {
                if i + 2 < array.len() {
                    if let (Some(sweep), Some(x), Some(y)) = (
                        value_f64(array.get(i)),
                        value_f64(array.get(i + 1)),
                        value_f64(array.get(i + 2)),
                    ) {
                        append_path_arc_points(&mut points, sweep, x, y);
                        i += 3;
                    }
                }
            }
            continue;
        }
        if i + 1 < array.len() {
            if let (Some(x), Some(y)) = (value_f64(array.get(i)), value_f64(array.get(i + 1))) {
                add_raw_point(&mut points, x, y);
                i += 2;
                continue;
            }
        }
        i += 1;
    }
    points
}

fn circle_region(cx: f64, cy: f64, radius: f64) -> Vec<CoordPoint> {
    (0..CIRCLE_SEGMENTS)
        .map(|index| {
            let angle = (2.0 * std::f64::consts::PI * index as f64) / CIRCLE_SEGMENTS as f64;
            coord_from_easy_units(cx + radius * angle.cos(), cy + radius * angle.sin())
        })
        .collect()
}

#[derive(Debug, Clone)]
struct PadRaw {
    designator: String,
    x: f64,
    y: f64,
    width: f64,
    height: f64,
    hole: f64,
    hole_slot: f64,
    hole_shape: String,
    rotation: f64,
    drill_direction: f64,
    layer_code: i32,
    shape: String,
    polygon_points: Option<Vec<RawPoint>>,
    custom_mask_expansion_units: Option<f64>,
}
#[derive(Debug, Clone)]
struct PolyRaw {
    layer_code: i32,
    width: f64,
    points: Vec<CoordPoint>,
}
#[derive(Debug, Clone, Copy)]
struct CircleRaw {
    layer_code: i32,
    width: f64,
    cx: f64,
    cy: f64,
    radius: f64,
}
#[derive(Debug, Clone, Copy)]
struct ArcRaw {
    layer_code: i32,
    width: f64,
    cx: f64,
    cy: f64,
    radius: f64,
    start_angle: f64,
    end_angle: f64,
}
#[derive(Debug, Clone)]
struct RegionRaw {
    layer_code: i32,
    points: Vec<CoordPoint>,
}
#[derive(Debug, Clone, Copy, PartialEq)]
struct RawPoint {
    x: f64,
    y: f64,
}

#[derive(Debug, Clone, Copy)]
struct CustomPadPart {
    x: f64,
    y: f64,
    width: f64,
    height: f64,
    shape: u8,
    corner_radius_percentage: u8,
}

#[derive(Debug, Clone, Copy)]
struct RectanglePart {
    min_x: f64,
    max_x: f64,
    min_y: f64,
    max_y: f64,
}
#[derive(Debug, Clone, Copy)]
struct CircleShape {
    cx: f64,
    cy: f64,
    radius: f64,
}
#[derive(Debug, Clone, Copy)]
struct AxisAlignedRect {
    center_x: f64,
    center_y: f64,
    width: f64,
    height: f64,
}
#[derive(Debug, Clone)]
struct Model3dRaw {
    title: String,
    uri: String,
    height_mm: Option<f64>,
    span_x_mil: f64,
    span_y_mil: f64,
    rotation_x: f64,
    rotation_y: f64,
    rotation_z: f64,
    offset_x_mil: f64,
    offset_y_mil: f64,
    offset_z_mil: f64,
}

#[derive(Debug, Default, Clone, Copy)]
struct StepPlanarBounds {
    min_x: Option<f64>,
    max_x: Option<f64>,
    min_y: Option<f64>,
    max_y: Option<f64>,
    min_z: Option<f64>,
    max_z: Option<f64>,
}

impl StepPlanarBounds {
    fn include(&mut self, x: f64, y: f64, z: f64) {
        self.min_x = Some(self.min_x.map_or(x, |value| value.min(x)));
        self.max_x = Some(self.max_x.map_or(x, |value| value.max(x)));
        self.min_y = Some(self.min_y.map_or(y, |value| value.min(y)));
        self.max_y = Some(self.max_y.map_or(y, |value| value.max(y)));
        self.min_z = Some(self.min_z.map_or(z, |value| value.min(z)));
        self.max_z = Some(self.max_z.map_or(z, |value| value.max(z)));
    }

    fn is_valid(self) -> bool {
        matches!((self.min_x, self.max_x, self.min_y, self.max_y, self.min_z, self.max_z),
            (Some(min_x), Some(max_x), Some(min_y), Some(max_y), Some(min_z), Some(max_z))
                if max_x > min_x && max_y > min_y && max_z >= min_z)
    }

    fn width_mm(self) -> f64 {
        self.max_x.unwrap_or_default() - self.min_x.unwrap_or_default()
    }

    fn height_mm(self) -> f64 {
        self.max_y.unwrap_or_default() - self.min_y.unwrap_or_default()
    }

    fn center_x_mm(self) -> f64 {
        (self.min_x.unwrap_or_default() + self.max_x.unwrap_or_default()) / 2.0
    }

    fn center_y_mm(self) -> f64 {
        (self.min_y.unwrap_or_default() + self.max_y.unwrap_or_default()) / 2.0
    }

    fn minimum_z_mm(self) -> f64 {
        self.min_z.unwrap_or_default()
    }
}
#[derive(Debug, Clone, Copy)]
struct Extents {
    min_x: f64,
    max_x: f64,
    min_y: f64,
    max_y: f64,
}

#[derive(Debug, Default, Clone, Copy)]
struct Bounds {
    min_x: Option<f64>,
    max_x: Option<f64>,
    min_y: Option<f64>,
    max_y: Option<f64>,
}
impl Bounds {
    fn update_span(&mut self, x1: f64, x2: f64, y1: f64, y2: f64) {
        self.update_x(x1.min(x2), x1.max(x2));
        self.update_y(y1.min(y2), y1.max(y2));
    }
    fn update_from_raw_points(&mut self, points: &[RawPoint]) {
        for point in points {
            self.update_span(point.x, point.x, point.y, point.y);
        }
    }
    fn update_x(&mut self, min: f64, max: f64) {
        self.min_x = Some(self.min_x.map_or(min, |value| value.min(min)));
        self.max_x = Some(self.max_x.map_or(max, |value| value.max(max)));
    }
    fn update_y(&mut self, min: f64, max: f64) {
        self.min_y = Some(self.min_y.map_or(min, |value| value.min(min)));
        self.max_y = Some(self.max_y.map_or(max, |value| value.max(max)));
    }
    fn finish(self) -> Option<Extents> {
        Some(Extents {
            min_x: self.min_x?,
            max_x: self.max_x?,
            min_y: self.min_y?,
            max_y: self.max_y?,
        })
    }
    fn from_raw_points(points: &[RawPoint]) -> Option<Extents> {
        let mut bounds = Bounds::default();
        bounds.update_from_raw_points(points);
        bounds.finish()
    }
}

fn pad_outline_region(pad: &PadRaw) -> Option<Vec<CoordPoint>> {
    if map_pad_shape(&pad.shape, pad.width, pad.height) == PAD_SHAPE_ROUNDED_RECTANGLE {
        return rounded_rect_pad_outline(
            pad.x,
            pad.y,
            pad.width,
            pad.height,
            pad.rotation,
            DEFAULT_CORNER_RADIUS_PERCENTAGE,
        );
    }
    if let Some(points) = &pad.polygon_points {
        let mut outline: Vec<CoordPoint> = points.iter().copied().map(raw_point_to_coord).collect();
        if outline.first() != outline.last() {
            if let Some(first) = outline.first().copied() {
                outline.push(first);
            }
        }
        return (outline.len() >= 4).then_some(outline);
    }
    rectangular_pad_outline(pad.x, pad.y, pad.width, pad.height, pad.rotation)
}

fn capsule_tail_pad_parts(pad: &PadRaw) -> Option<[CustomPadPart; 2]> {
    let points = pad.polygon_points.as_deref()?;
    let bounds = Bounds::from_raw_points(points)?;
    let horizontal = (bounds.max_x - bounds.min_x) >= (bounds.max_y - bounds.min_y);
    let to_uv = |point: RawPoint| {
        if horizontal {
            (point.x, point.y)
        } else {
            (point.y, point.x)
        }
    };
    let (min_u, max_u, min_v, max_v) = if horizontal {
        (bounds.min_x, bounds.max_x, bounds.min_y, bounds.max_y)
    } else {
        (bounds.min_y, bounds.max_y, bounds.min_x, bounds.max_x)
    };
    let full_span = max_v - min_v;
    let long_span = max_u - min_u;
    if full_span <= 0.000_001 || long_span < full_span * 1.2 {
        return None;
    }

    let center_v = (min_v + max_v) / 2.0;
    if points.iter().any(|point| {
        let (u, v) = to_uv(*point);
        !points.iter().any(|candidate| {
            let (candidate_u, candidate_v) = to_uv(*candidate);
            (candidate_u - u).abs() <= CUSTOM_PAD_SYMMETRY_TOLERANCE_UNITS
                && (candidate_v - (2.0 * center_v - v)).abs() <= CUSTOM_PAD_SYMMETRY_TOLERANCE_UNITS
        })
    }) {
        return None;
    }

    let extreme_span = |extreme_u: f64| -> Option<(f64, f64)> {
        let mut low = f64::INFINITY;
        let mut high = f64::NEG_INFINITY;
        for point in points {
            let (u, v) = to_uv(*point);
            if (u - extreme_u).abs() <= CUSTOM_PAD_SYMMETRY_TOLERANCE_UNITS {
                low = low.min(v);
                high = high.max(v);
            }
        }
        (low.is_finite() && high.is_finite()).then_some((low, high))
    };
    let min_tip = extreme_span(min_u)?;
    let max_tip = extreme_span(max_u)?;
    let min_tip_span = min_tip.1 - min_tip.0;
    let max_tip_span = max_tip.1 - max_tip.0;
    let tail_positive = max_tip_span > min_tip_span;
    let (tip_u, tip_low, tip_high, rounded_u) = if tail_positive {
        (max_u, max_tip.0, max_tip.1, min_u)
    } else {
        (min_u, min_tip.0, min_tip.1, max_u)
    };
    let tip_span = tip_high - tip_low;
    if tip_span < full_span * 0.15
        || tip_span > full_span * 0.75
        || (tip_low + tip_high - 2.0 * center_v).abs() > CUSTOM_PAD_SYMMETRY_TOLERANCE_UNITS * 2.0
    {
        return None;
    }

    let mut join_u: Option<f64> = None;
    for point in points {
        let (u, v) = to_uv(*point);
        if (u - tip_u).abs() <= CUSTOM_PAD_SYMMETRY_TOLERANCE_UNITS {
            continue;
        }
        let on_tail_edge = (v - tip_low).abs() <= CUSTOM_PAD_SYMMETRY_TOLERANCE_UNITS
            || (v - tip_high).abs() <= CUSTOM_PAD_SYMMETRY_TOLERANCE_UNITS;
        if on_tail_edge {
            join_u = Some(join_u.map_or(u, |current| {
                if tail_positive {
                    current.max(u)
                } else {
                    current.min(u)
                }
            }));
        }
    }
    let join_u = join_u?;
    let capsule_width = (join_u - rounded_u).abs();
    if capsule_width < full_span * 1.1 {
        return None;
    }
    let geometric_capsule_center_u = (rounded_u + join_u) / 2.0;
    let (source_center_u, source_center_v) = if horizontal {
        (pad.x, pad.y)
    } else {
        (pad.y, pad.x)
    };
    if (source_center_u - geometric_capsule_center_u).abs() > full_span * 0.1
        || (source_center_v - center_v).abs() > full_span * 0.1
    {
        return None;
    }
    let cap_center_u = join_u + (if tail_positive { -1.0 } else { 1.0 }) * full_span / 2.0;
    let tail_width = (tip_u - cap_center_u).abs();
    if tail_width <= 0.000_001 {
        return None;
    }
    let tail_center_u = (tip_u + cap_center_u) / 2.0;

    let make_part = |center_u: f64,
                     center_v_value: f64,
                     size_u: f64,
                     size_v: f64,
                     shape: u8,
                     corner_radius_percentage: u8| {
        if horizontal {
            CustomPadPart {
                x: center_u,
                y: center_v_value,
                width: size_u,
                height: size_v,
                shape,
                corner_radius_percentage,
            }
        } else {
            CustomPadPart {
                x: center_v_value,
                y: center_u,
                width: size_v,
                height: size_u,
                shape,
                corner_radius_percentage,
            }
        }
    };

    Some([
        make_part(
            source_center_u,
            source_center_v,
            capsule_width,
            full_span,
            PAD_SHAPE_ROUNDED_RECTANGLE,
            100,
        ),
        make_part(
            tail_center_u,
            source_center_v,
            tail_width,
            tip_span,
            PAD_SHAPE_RECTANGULAR,
            0,
        ),
    ])
}

fn polygon_pad_parts(pad: &PadRaw) -> Option<Vec<CustomPadPart>> {
    let points = normalized_polygon_points(pad.polygon_points.as_deref()?);
    if points.len() < 3 {
        return None;
    }

    let mut y_levels: Vec<f64> = points.iter().map(|point| point.y).collect();
    y_levels.sort_by(f64::total_cmp);
    y_levels.dedup_by(|left, right| (*left - *right).abs() <= RECT_EDGE_TOLERANCE_UNITS);
    if y_levels.len() < 2 {
        return None;
    }

    let mut rectangles: Vec<RectanglePart> = Vec::new();
    for levels in y_levels.windows(2) {
        let y0 = levels[0];
        let y1 = levels[1];
        let band_height = y1 - y0;
        if band_height <= RECT_EDGE_TOLERANCE_UNITS {
            continue;
        }

        let inset = (band_height * 1.0e-3).max(1.0e-9);
        let lower_intervals = polygon_scan_intervals(&points, y0 + inset)?;
        let upper_intervals = polygon_scan_intervals(&points, y1 - inset)?;
        let midpoint_intervals = polygon_scan_intervals(&points, (y0 + y1) / 2.0)?;
        if midpoint_intervals.is_empty() {
            continue;
        }

        let max_boundary_shift =
            if lower_intervals.len() == upper_intervals.len() && !lower_intervals.is_empty() {
                lower_intervals
                    .iter()
                    .zip(&upper_intervals)
                    .map(|(lower, upper)| (lower.0 - upper.0).abs().max((lower.1 - upper.1).abs()))
                    .fold(0.0, f64::max)
            } else {
                midpoint_intervals
                    .iter()
                    .map(|interval| interval.1 - interval.0)
                    .fold(0.0, f64::max)
            };
        let subdivisions = ((max_boundary_shift / CUSTOM_PAD_EDGE_APPROXIMATION_UNITS).ceil()
            as usize)
            .clamp(1, CUSTOM_PAD_MAX_BAND_SUBDIVISIONS);

        for subdivision in 0..subdivisions {
            let sub_y0 = y0 + band_height * subdivision as f64 / subdivisions as f64;
            let sub_y1 = y0 + band_height * (subdivision + 1) as f64 / subdivisions as f64;
            let scan_y = (sub_y0 + sub_y1) / 2.0;
            for (min_x, max_x) in polygon_scan_intervals(&points, scan_y)? {
                if max_x - min_x <= RECT_EDGE_TOLERANCE_UNITS {
                    continue;
                }
                merge_or_push_rectangle(
                    &mut rectangles,
                    RectanglePart {
                        min_x,
                        max_x,
                        min_y: sub_y0,
                        max_y: sub_y1,
                    },
                );
            }
        }
    }

    (!rectangles.is_empty()).then(|| {
        rectangles
            .into_iter()
            .map(|rectangle| CustomPadPart {
                x: (rectangle.min_x + rectangle.max_x) / 2.0,
                y: (rectangle.min_y + rectangle.max_y) / 2.0,
                width: rectangle.max_x - rectangle.min_x,
                height: rectangle.max_y - rectangle.min_y,
                shape: PAD_SHAPE_RECTANGULAR,
                corner_radius_percentage: 0,
            })
            .collect()
    })
}

fn normalized_polygon_points(points: &[RawPoint]) -> Vec<RawPoint> {
    let mut normalized = Vec::with_capacity(points.len());
    for point in points {
        if normalized.last().is_none_or(|previous: &RawPoint| {
            (previous.x - point.x).abs() > RECT_EDGE_TOLERANCE_UNITS
                || (previous.y - point.y).abs() > RECT_EDGE_TOLERANCE_UNITS
        }) {
            normalized.push(*point);
        }
    }
    if normalized.len() > 1 {
        let first = normalized[0];
        let last = normalized[normalized.len() - 1];
        if (first.x - last.x).abs() <= RECT_EDGE_TOLERANCE_UNITS
            && (first.y - last.y).abs() <= RECT_EDGE_TOLERANCE_UNITS
        {
            normalized.pop();
        }
    }
    normalized
}

fn polygon_scan_intervals(points: &[RawPoint], scan_y: f64) -> Option<Vec<(f64, f64)>> {
    let mut intersections = Vec::new();
    for index in 0..points.len() {
        let start = points[index];
        let end = points[(index + 1) % points.len()];
        let min_y = start.y.min(end.y);
        let max_y = start.y.max(end.y);
        if max_y - min_y <= 1.0e-9 || scan_y < min_y || scan_y >= max_y {
            continue;
        }
        let ratio = (scan_y - start.y) / (end.y - start.y);
        intersections.push(start.x + (end.x - start.x) * ratio);
    }
    intersections.sort_by(f64::total_cmp);
    if intersections.len() % 2 != 0 {
        return None;
    }

    let intervals: Vec<(f64, f64)> = intersections
        .chunks_exact(2)
        .filter_map(|pair| {
            let min_x = pair[0];
            let max_x = pair[1];
            (max_x - min_x > RECT_EDGE_TOLERANCE_UNITS).then_some((min_x, max_x))
        })
        .collect();
    Some(intervals)
}

fn merge_or_push_rectangle(rectangles: &mut Vec<RectanglePart>, candidate: RectanglePart) {
    if let Some(existing) = rectangles.iter_mut().rev().find(|existing| {
        (existing.min_x - candidate.min_x).abs() <= RECT_EDGE_TOLERANCE_UNITS
            && (existing.max_x - candidate.max_x).abs() <= RECT_EDGE_TOLERANCE_UNITS
            && (existing.max_y - candidate.min_y).abs() <= RECT_EDGE_TOLERANCE_UNITS
    }) {
        existing.max_y = candidate.max_y;
    } else {
        rectangles.push(candidate);
    }
}

fn axis_aligned_rect_from_points(points: &[RawPoint]) -> Option<AxisAlignedRect> {
    let extents = Bounds::from_raw_points(points)?;
    let width = extents.max_x - extents.min_x;
    let height = extents.max_y - extents.min_y;
    if width <= 0.000_001 || height <= 0.000_001 {
        return None;
    }

    let near = |left: f64, right: f64| (left - right).abs() <= RECT_EDGE_TOLERANCE_UNITS;
    if points.iter().any(|point| {
        !near(point.x, extents.min_x)
            && !near(point.x, extents.max_x)
            && !near(point.y, extents.min_y)
            && !near(point.y, extents.max_y)
    }) {
        return None;
    }

    for (x, y) in [
        (extents.min_x, extents.min_y),
        (extents.min_x, extents.max_y),
        (extents.max_x, extents.min_y),
        (extents.max_x, extents.max_y),
    ] {
        if !points
            .iter()
            .any(|point| near(point.x, x) && near(point.y, y))
        {
            return None;
        }
    }

    (width > 0.000_001 && height > 0.000_001).then_some(AxisAlignedRect {
        center_x: (extents.min_x + extents.max_x) / 2.0,
        center_y: (extents.min_y + extents.max_y) / 2.0,
        width,
        height,
    })
}

fn rectangular_pad_outline(
    center_x: f64,
    center_y: f64,
    width: f64,
    height: f64,
    rotation_degrees: f64,
) -> Option<Vec<CoordPoint>> {
    if width <= 0.0 || height <= 0.0 {
        return None;
    }
    let half_w = width / 2.0;
    let half_h = height / 2.0;
    let angle = normalize_angle(rotation_degrees).to_radians();
    let sin = angle.sin();
    let cos = angle.cos();
    let corners = [
        (-half_w, -half_h),
        (half_w, -half_h),
        (half_w, half_h),
        (-half_w, half_h),
    ];
    let mut outline = Vec::with_capacity(5);
    for (dx, dy) in corners {
        let x = center_x + dx * cos - dy * sin;
        let y = center_y + dx * sin + dy * cos;
        outline.push(coord_from_easy_units(x, y));
    }
    outline.push(outline[0]);
    Some(outline)
}

fn rounded_rect_pad_outline(
    center_x: f64,
    center_y: f64,
    width: f64,
    height: f64,
    rotation_degrees: f64,
    corner_radius_percentage: u8,
) -> Option<Vec<CoordPoint>> {
    if width <= 0.0 || height <= 0.0 {
        return None;
    }

    let half_w = width / 2.0;
    let half_h = height / 2.0;
    let max_radius = half_w.min(half_h);
    let radius =
        (width.min(height) * f64::from(corner_radius_percentage) / 200.0).clamp(0.0, max_radius);
    if radius <= 1e-9 {
        return rectangular_pad_outline(center_x, center_y, width, height, rotation_degrees);
    }

    let angle = normalize_angle(rotation_degrees).to_radians();
    let (sin, cos) = angle.sin_cos();
    let mut outline = Vec::with_capacity(ROUNDED_RECT_CORNER_SEGMENTS * 4 + 5);

    let mut push_local = |local_x: f64, local_y: f64| {
        let x = center_x + local_x * cos - local_y * sin;
        let y = center_y + local_x * sin + local_y * cos;
        let point = coord_from_easy_units(x, y);
        if outline.last().copied() != Some(point) {
            outline.push(point);
        }
    };

    push_local(-half_w + radius, -half_h);
    push_local(half_w - radius, -half_h);
    push_rounded_corner(
        &mut push_local,
        half_w - radius,
        -half_h + radius,
        radius,
        -90.0,
        0.0,
    );
    push_local(half_w, half_h - radius);
    push_rounded_corner(
        &mut push_local,
        half_w - radius,
        half_h - radius,
        radius,
        0.0,
        90.0,
    );
    push_local(-half_w + radius, half_h);
    push_rounded_corner(
        &mut push_local,
        -half_w + radius,
        half_h - radius,
        radius,
        90.0,
        180.0,
    );
    push_local(-half_w, -half_h + radius);
    push_rounded_corner(
        &mut push_local,
        -half_w + radius,
        -half_h + radius,
        radius,
        180.0,
        270.0,
    );

    if let Some(first) = outline.first().copied() {
        outline.push(first);
    }
    Some(outline)
}

fn push_rounded_corner(
    push_local: &mut impl FnMut(f64, f64),
    center_x: f64,
    center_y: f64,
    radius: f64,
    start_degrees: f64,
    end_degrees: f64,
) {
    for step in 1..=ROUNDED_RECT_CORNER_SEGMENTS {
        let t = step as f64 / ROUNDED_RECT_CORNER_SEGMENTS as f64;
        let angle = (start_degrees + (end_degrees - start_degrees) * t).to_radians();
        push_local(
            center_x + radius * angle.cos(),
            center_y + radius * angle.sin(),
        );
    }
}

fn pad_shape_region_params(v7_layer: &str) -> Vec<(String, String)> {
    vec![
        ("V7_LAYER".to_string(), v7_layer.to_string()),
        ("SUBPOLYINDEX".to_string(), "-1".to_string()),
        ("UNIONINDEX".to_string(), "0".to_string()),
        ("ARCRESOLUTION".to_string(), "0.5mil".to_string()),
        ("ISSHAPEBASED".to_string(), "FALSE".to_string()),
        ("CAVITYHEIGHT".to_string(), "0mil".to_string()),
    ]
}

fn solder_mask_region_layers(layer_code: i32, hole_mm: f64) -> Vec<(u8, &'static str)> {
    if layer_code == 2 {
        vec![(LAYER_BOTTOM_SOLDER, "BOTTOMSOLDER")]
    } else if layer_code == 12 || hole_mm > 0.000_001 {
        vec![
            (LAYER_TOP_SOLDER, "TOPSOLDER"),
            (LAYER_BOTTOM_SOLDER, "BOTTOMSOLDER"),
        ]
    } else {
        vec![(LAYER_TOP_SOLDER, "TOPSOLDER")]
    }
}

#[cfg(test)]
mod tests {
    use super::{
        FOOTPRINT_UNIT_TO_MM, RawPoint, build_pcblib_from_payload, easyeda_zxy_to_altium_xyz,
        normalize_footprint_description, parse_path_raw_points, raw_from_mils,
        rectangular_pad_outline, rotate_step_point_zxy,
    };
    use crate::pcblib::{
        LAYER_BOTTOM, LAYER_MECHANICAL_2, LAYER_MECHANICAL_9, LAYER_MULTI, LAYER_TOP,
        LAYER_TOP_OVERLAY, PAD_HOLE_ROUND, PAD_HOLE_SLOT, PAD_SHAPE_RECTANGULAR,
        PAD_SHAPE_ROUNDED_RECTANGLE,
    };
    use serde_json::json;

    #[test]
    fn converts_easyeda_zxy_rotation_to_equivalent_altium_xyz_rotation() {
        let samples = [
            (0.0, 0.0, 90.0),
            (10.0, 20.0, 90.0),
            (0.0, 90.0, 180.0),
            (35.0, 275.0, 123.0),
        ];
        let points = [(1.0, 2.0, 3.0), (-4.0, 0.5, 7.0), (0.0, -2.0, 1.0)];

        for (easy_x, easy_y, easy_z) in samples {
            let (altium_x, altium_y, altium_z) = easyeda_zxy_to_altium_xyz(easy_x, easy_y, easy_z);
            for (x, y, z) in points {
                let expected = rotate_step_point_zxy(x, y, z, easy_x, easy_y, easy_z);
                let actual = rotate_point_altium_xyz(x, y, z, altium_x, altium_y, altium_z);
                assert!((expected.0 - actual.0).abs() < 1.0e-9);
                assert!((expected.1 - actual.1).abs() < 1.0e-9);
                assert!((expected.2 - actual.2).abs() < 1.0e-9);
            }
        }

        assert_eq!(
            easyeda_zxy_to_altium_xyz(0.0, 90.0, 180.0),
            (0.0, 270.0, 180.0)
        );
    }

    #[test]
    fn changes_embedded_model_id_when_placement_transform_changes() {
        let source = r#"["DOCTYPE","FOOTPRINT","1.8"]
["PAD","e1",0,"",1,"1",0,0,0,null,["RECT",10,20],[],0,0,0,1]"#;
        let first = json!({"result": {"dataStr": source, "model_3d": {
            "title":"EDGE", "uri":"same-model", "transform":"100,100,0,180,0,90,0,0,0"
        }}});
        let second = json!({"result": {"dataStr": source, "model_3d": {
            "title":"EDGE", "uri":"same-model", "transform":"100,100,0,180,0,270,0,0,0"
        }}});
        let step = b"ISO-10303-21;END-ISO-10303-21;";

        let first_library = build_pcblib_from_payload(&first, "EDGE", Some(step)).unwrap();
        let second_library = build_pcblib_from_payload(&second, "EDGE", Some(step)).unwrap();

        assert_ne!(first_library.models[0].id, second_library.models[0].id);
        assert_eq!(
            first_library.models[0].id,
            first_library.components[0].bodies[0].model_id
        );
        assert_eq!(
            second_library.models[0].id,
            second_library.components[0].bodies[0].model_id
        );
    }

    fn rotate_point_altium_xyz(
        x: f64,
        y: f64,
        z: f64,
        rotation_x_degrees: f64,
        rotation_y_degrees: f64,
        rotation_z_degrees: f64,
    ) -> (f64, f64, f64) {
        let (sin_x, cos_x) = rotation_x_degrees.to_radians().sin_cos();
        let (sin_y, cos_y) = rotation_y_degrees.to_radians().sin_cos();
        let (sin_z, cos_z) = rotation_z_degrees.to_radians().sin_cos();
        let x1 = x;
        let y1 = y * cos_x - z * sin_x;
        let z1 = y * sin_x + z * cos_x;
        let x2 = x1 * cos_y + z1 * sin_y;
        let y2 = y1;
        let z2 = -x1 * sin_y + z1 * cos_y;
        (x2 * cos_z - y2 * sin_z, x2 * sin_z + y2 * cos_z, z2)
    }

    #[test]
    fn builds_pcblib_primitives_from_easyeda_footprint() {
        let payload = json!({"result": {"dataStr": r#"["DOCTYPE","FOOTPRINT","1.8"]
["PAD","e1",0,"",1,"1",10,20,90,null,["OVAL",30,40],[],0,0,0,1]
["TRACK","t1",0,"",3,6,0,0,10,0]
["CIRCLE","c1",0,"",3,2,5,5,2]
["FILL","f1",0,"",3,0.2,0,[[0,0,"L",10,0,10,10,0,10,0,0]],0]"#, "model_3d": {"title":"BODY-H1.2", "uri":"modeluuid", "transform":"100,200,0,90,10,20,1.5,-2,3"}}});
        let library =
            build_pcblib_from_payload(&payload, "TEST", Some(b"ISO-10303-21;END-ISO-10303-21;"))
                .unwrap();
        let component = &library.components[0];
        assert_eq!(component.pads.len(), 1);
        assert_eq!(component.tracks.len(), 1);
        assert_eq!(component.arcs.len(), 1);
        assert_eq!(component.regions.len(), 2);
        assert!(
            component
                .regions
                .iter()
                .any(|region| region.layer == LAYER_MECHANICAL_9)
        );
        assert_eq!(component.bodies.len(), 1);
        assert_eq!(library.models.len(), 1);
        let expected_rotation = easyeda_zxy_to_altium_xyz(10.0, 20.0, 90.0);
        assert_eq!(component.bodies[0].model_3d_rot_x, expected_rotation.0);
        assert_eq!(component.bodies[0].model_3d_rot_y, expected_rotation.1);
        assert_eq!(component.bodies[0].model_3d_rot_z, expected_rotation.2);
        assert_eq!(component.bodies[0].model_2d_location.x, 15_000);
        assert_eq!(component.bodies[0].model_2d_location.y, -20_000);
        assert_eq!(component.bodies[0].model_3d_dz_raw, -30_000);
        assert_eq!(library.models[0].rotation_x, expected_rotation.0);
        assert_eq!(library.models[0].rotation_y, expected_rotation.1);
        assert_eq!(library.models[0].rotation_z, expected_rotation.2);
        assert_eq!(library.models[0].dz_raw, -30_000);
    }

    #[test]
    fn ignores_easyeda_component_marking_layer_graphics() {
        let payload = json!({"result": {"dataStr": r#"["DOCTYPE","FOOTPRINT","1.8"]
["PAD","e1",0,"",1,"1",-31.5,-15.75,0,null,["RECT",30,40],[],0,0,0,1]
["FILL","mark-fill",0,"",49,0.2,0,[["CIRCLE",-31.5,-15.75,2.361]],0]
["TRACK","mark-track",0,"",49,1,-10,0,10,0]
["CIRCLE","mark-circle",0,"",49,1,0,0,5]
["ARC","mark-arc",0,"",49,1,0,0,5,0,180]
["POLY","mark-poly",0,"",49,1,[0,0,"L",10,0,10,10,0,10,0,0],0]"#}});
        let library = build_pcblib_from_payload(&payload, "COMPONENT-MARKING", None).unwrap();
        let component = &library.components[0];

        assert_eq!(component.pads.len(), 1);
        assert!(
            component
                .tracks
                .iter()
                .all(|track| track.layer != LAYER_TOP_OVERLAY)
        );
        assert!(
            component
                .arcs
                .iter()
                .all(|arc| arc.layer != LAYER_TOP_OVERLAY)
        );
        assert!(
            component
                .regions
                .iter()
                .all(|region| region.layer != LAYER_TOP_OVERLAY)
        );
    }

    #[test]
    fn centers_asymmetric_to263_step_before_applying_jlc_placement() {
        let payload = json!({"result": {"dataStr": r#"["DOCTYPE","FOOTPRINT","1.8"]
["PAD","gate",0,"",1,"1",-200,100,0,null,["RECT",157.48,51.18],[],0,0,0,1]
["PAD","drain",0,"",1,"4",200,0,90,null,["RECT",416,330],[],0,0,0,1]"#, "model_3d": {"title":"TO-263", "uri":"modeluuid", "transform":"401.574,591.64307,0,270,0,0,47.244,0,0"}}});
        let step = br#"ISO-10303-21;
#1=CARTESIAN_POINT('',(-5.1,-0.010467,0.0));
#2=CARTESIAN_POINT('',(5.1,15.017297,4.5));
#3=VERTEX_POINT('',#1);
#4=VERTEX_POINT('',#2);
END-ISO-10303-21;"#;

        let library = build_pcblib_from_payload(&payload, "TO-263", Some(step)).unwrap();
        let body = &library.components[0].bodies[0];
        let expected_x_mil = 47.244 - ((-0.010467 + 15.017297) / 2.0 / FOOTPRINT_UNIT_TO_MM);

        assert_eq!(body.model_3d_rot_z, 270.0);
        assert_eq!(body.model_2d_location.x, raw_from_mils(expected_x_mil));
        assert_eq!(body.model_2d_location.y, 0);
    }

    #[test]
    fn keeps_centered_tssop_step_at_jlc_offset() {
        let payload = json!({"result": {"dataStr": r#"["DOCTYPE","FOOTPRINT","1.8"]
["PAD","e1",0,"",1,"1",0,0,0,null,["RECT",10,20],[],0,0,0,1]"#, "model_3d": {"title":"TSSOP-20", "uri":"modeluuid", "transform":"251.969,255.906,0,90,0,0,0.0005,0,0"}}});
        let step = br#"ISO-10303-21;
#1=CARTESIAN_POINT('',(-3.202815,-3.25,-0.02));
#2=CARTESIAN_POINT('',(3.202815,3.25,1.03));
#3=VERTEX_POINT('',#1);
#4=VERTEX_POINT('',#2);
END-ISO-10303-21;"#;

        let library = build_pcblib_from_payload(&payload, "TSSOP-20", Some(step)).unwrap();
        let body = &library.components[0].bodies[0];

        assert_eq!(body.model_3d_rot_z, 90.0);
        assert_eq!(body.model_2d_location.x, 5);
        assert_eq!(body.model_2d_location.y, 0);
    }

    #[test]
    fn applies_easyeda_origin_before_side_mount_rotation() {
        let payload = json!({"result": {"dataStr": r#"["DOCTYPE","FOOTPRINT","1.8"]
["PAD","top",0,"",1,"1",0,0,0,null,["RECT",40,80],[],0,0,0,1]
["PAD","bottom",0,"",2,"2",100,0,0,null,["RECT",40,80],[],0,0,0,1]"#, "model_3d": {"title":"SMA-SMD", "uri":"sma-model", "transform":"255.905,255.905,0,180,0,90,-23.62,0,17.717"}}});
        let step = br#"ISO-10303-21;
#1=CARTESIAN_POINT('',(-3.25,-3.25,-4.0));
#2=CARTESIAN_POINT('',(3.25,3.251,9.5));
#3=VERTEX_POINT('',#1);
#4=VERTEX_POINT('',#2);
END-ISO-10303-21;"#;

        let library = build_pcblib_from_payload(&payload, "SMA-SMD", Some(step)).unwrap();
        let body = &library.components[0].bodies[0];
        let expected_x_mil = -23.62 + 4.0 / FOOTPRINT_UNIT_TO_MM;
        let expected_y_mil = 0.0005 / FOOTPRINT_UNIT_TO_MM;
        let expected_z_mil = 17.717;

        assert_eq!(body.model_3d_rot_x, 0.0);
        assert_eq!(body.model_3d_rot_y, 270.0);
        assert_eq!(body.model_3d_rot_z, 180.0);
        assert_eq!(body.model_2d_location.x, raw_from_mils(expected_x_mil));
        assert_eq!(body.model_2d_location.y, raw_from_mils(expected_y_mil));
        assert_eq!(body.model_3d_dz_raw, raw_from_mils(expected_z_mil));
    }

    #[test]
    fn converts_negative_through_hole_model_z_offset_to_altium_axis() {
        let payload = json!({"result": {"dataStr": r#"["DOCTYPE","FOOTPRINT","1.8"]
["PAD","e1",0,"",1,"1",0,0,0,null,["ELLIPSE",60,60],[],40,0,0,1]
["FILL","body",0,"",48,0.2,0,[[-100,80,"L",100,80,100,-80,-100,-80,-100,80]],0]"#, "model_3d": {"title":"DIP-8", "uri":"modeluuid", "transform":"377.952,309.842,0,0,0,0,0,0,-137.795"}}});
        let library =
            build_pcblib_from_payload(&payload, "DIP-8", Some(b"ISO-10303-21;END-ISO-10303-21;"))
                .unwrap();

        assert_eq!(library.components[0].bodies[0].model_3d_dz_raw, 1_377_950);
        assert_eq!(library.models[0].dz_raw, 1_377_950);
    }

    #[test]
    fn aligns_radial_through_hole_step_lower_plane_to_jlc_offset() {
        let payload = json!({"result": {"dataStr": r#"["DOCTYPE","FOOTPRINT","1.8"]
["PAD","p1",0,"",1,"1",-68.8976,0,0,null,["ELLIPSE",62.9921,62.9921],[],39.3701,0,0,1]
["PAD","p2",0,"",1,"2",68.8976,0,0,null,["ELLIPSE",62.9921,62.9921],[],39.3701,0,0,1]"#, "model_3d": {"title":"D8xL9mm", "uri":"radial-model", "transform":"314.96,314.862,0,180,0,0,0,0,-137.795"}}});
        let step = br#"ISO-10303-21;
#1=CARTESIAN_POINT('',(-1.75,0.0,-3.5));
#2=CARTESIAN_POINT('',(1.75,0.0,8.001));
#3=VERTEX_POINT('',#1);
#4=VERTEX_POINT('',#2);
END-ISO-10303-21;"#;

        let library = build_pcblib_from_payload(&payload, "RADIAL-CAP", Some(step)).unwrap();
        let body = &library.components[0].bodies[0];

        assert_eq!(body.model_3d_rot_z, 180.0);
        assert_eq!(body.model_3d_dz_raw, 0);
        assert_eq!(library.models[0].dz_raw, 0);
    }

    #[test]
    fn embeds_supplied_step_without_model_metadata() {
        let step = b"ISO-10303-21;END-ISO-10303-21;";
        let payload = json!({"result": {"dataStr": r#"["DOCTYPE","FOOTPRINT","1.8"]
["PAD","e1",0,"",1,"A1",0,0,0,null,["ELLIPSE",16,16],[],0,0,0,1]
["FILL","body",0,"",48,0.2,0,[[-20,20,"L",20,20,20,-20,-20,-20,-20,20]],0]"#}});
        let library = build_pcblib_from_payload(&payload, "NO-META", Some(step)).unwrap();
        let component = &library.components[0];

        assert_eq!(component.bodies.len(), 1);
        assert_eq!(library.models.len(), 1);
        assert_eq!(component.bodies[0].model_id, library.models[0].id);
        assert_eq!(library.models[0].name, "NO-META.step");
        assert_eq!(library.models[0].step_data, step);
        assert_eq!(library.models[0].rotation_x, 0.0);
        assert_eq!(library.models[0].rotation_y, 0.0);
        assert_eq!(component.bodies[0].model_3d_rot_z, 0.0);
        assert_eq!(library.models[0].rotation_z, 0.0);
    }

    #[test]
    fn keeps_copper_rotation_separate_from_drill_direction() {
        let payload = json!({"result": {"dataStr": r#"["DOCTYPE","FOOTPRINT","1.8"]
["PAD","e106",0,"",1,"1",-108.27,-167.32,0,null,["OVAL",10.63,59.055],[],0,0,90,1]"#}});
        let library = build_pcblib_from_payload(&payload, "LQFP-48", None).unwrap();
        let pad = &library.components[0].pads[0];

        assert_eq!(pad.size_top.x, 106_300);
        assert_eq!(pad.size_top.y, 590_550);
        assert_eq!(pad.rotation, 0.0);
        assert_eq!(pad.corner_radius_percentage, 100);
    }

    #[test]
    fn preserves_new_pad_local_dimensions_and_explicit_rotation() {
        let payload = json!({"result": {"dataStr": r#"["DOCTYPE","FOOTPRINT","1.8"]
["PAD","e1",0,"",1,"1",0,0,90,null,["OVAL",10.63,59.055],[],0,0,270,1]"#}});
        let library = build_pcblib_from_payload(&payload, "EXPLICIT-ROTATION", None).unwrap();
        let pad = &library.components[0].pads[0];

        assert_eq!(pad.size_top.x, 106_300);
        assert_eq!(pad.size_top.y, 590_550);
        assert_eq!(pad.rotation, 90.0);
    }

    #[test]
    fn reads_legacy_hole_data_after_the_copper_shape() {
        let payload = json!({"result": {"dataStr": r#"["DOCTYPE","FOOTPRINT","1.8"]
["PAD","e1",0,"",12,"1",0,0,0,null,["ROUND",40,40],["ROUND",20],0,0,0,1]"#}});
        let library = build_pcblib_from_payload(&payload, "LEGACY-HOLE", None).unwrap();
        let pad = &library.components[0].pads[0];

        assert_eq!(pad.hole_size_raw, 200_000);
        assert!(pad.is_plated);
    }

    #[test]
    fn skips_body_when_step_model_is_missing() {
        let payload = json!({"result": {"display_title": "QFN-60_L7.0-W7.0-P0.40-TL-EP3.4", "dataStr": r#"["DOCTYPE","FOOTPRINT","1.8"]
["PAD","e1",0,"",1,"1",0,0,0,null,["RECT",20,30,0],[],0,0,0,1]
["POLY","body",0,"",48,2,[-120,120,"L",120,120,120,-120,-120,-120,-120,120],0]"#}});
        let library = build_pcblib_from_payload(&payload, "RP2350A_C42411118", None).unwrap();
        let component = &library.components[0];
        assert_eq!(library.models.len(), 0);
        assert_eq!(component.bodies.len(), 0);
    }

    #[test]
    fn builds_rotated_rectangular_outline_regions() {
        let outline = rectangular_pad_outline(-57.09, 19.38, 11.811, 39.37, 90.0).unwrap();
        assert_eq!(outline.len(), 5);
        assert_eq!(outline.first(), outline.last());
    }

    #[test]
    fn exports_poly_pad_as_connected_electrical_rectangles() {
        let payload = json!({"result": {"dataStr": r#"["DOCTYPE","FOOTPRINT","1.8"]
["PAD","e1",0,"",1,"20",-39.37,61.39,0,null,["POLY",[-45.315,76.467,"L",-45.315,51.985,-37.945,44.948,-33.474,44.863,-33.419,76.471,-45.315,76.467]],[],0.003,-0.003,90,1,0,1.9689999999999999,1.9689999999999999,0,0,0]"#}});
        let library =
            build_pcblib_from_payload(&payload, "UFQFPN-20_L3.0-W3.0-P0.50-TL", None).unwrap();
        let component = &library.components[0];
        assert!(component.pads.len() > 1);
        assert!(component.pads.iter().all(|pad| pad.designator == "20"));
        assert!(
            component
                .pads
                .iter()
                .all(|pad| pad.shape_top == PAD_SHAPE_RECTANGULAR && pad.layer == LAYER_TOP)
        );
        assert!(component.regions.is_empty());
        assert!(
            component
                .pads
                .iter()
                .all(|pad| pad.solder_mask_expansion_raw == 19_690)
        );
        assert_eq!(component.extended_primitive_information.len(), 0);
    }

    #[test]
    fn exports_sot89_capsule_tail_as_connected_electrical_pads() {
        let payload = json!({"result": {"dataStr": r#"["DOCTYPE","FOOTPRINT","1.8"]
["PAD","e12",0,"",1,"2",-53.395,-0.005,90,["ROUND",0,0],["POLY",[-89.89,37.395,"L",-16.89,37.395,10,30,17.58,12.986,84.404,12.986,84.404,-12.998,17.58,-12.998,10,-30,-16.89,-37.409,-89.89,-37.409,-116,-28,-127.281,-0.884,-127.281,0.87,-116,28,-89.89,37.395]],[],0,0,90,1,0,1.969,1.969,0,0,0]"#}});
        let library =
            build_pcblib_from_payload(&payload, "SOT-89-3_L4.5-W2.5-P1.50-LS4.2-BR", None).unwrap();
        let component = &library.components[0];

        assert_eq!(component.pads.len(), 2);
        assert!(component.pads.iter().all(|pad| pad.designator == "2"));
        assert_eq!(component.pads[0].shape_top, PAD_SHAPE_ROUNDED_RECTANGLE);
        assert_eq!(component.pads[0].corner_radius_percentage, 100);
        assert_eq!(component.pads[1].shape_top, PAD_SHAPE_RECTANGULAR);
        assert!(component.pads[0].size_top.x > 1_400_000);
        assert!(component.pads[0].size_top.y > 700_000);
        assert!(component.pads[1].size_top.x > 1_000_000);
        assert!(component.pads[1].size_top.y > 200_000);
        assert!(component.regions.is_empty());
        assert_eq!(component.pads[0].solder_mask_expansion_raw, 19_690);
        assert_eq!(component.pads[1].solder_mask_expansion_raw, 19_690);
    }

    #[test]
    fn exports_inn100fq016a_comb_pads_as_exact_connected_rectangles() {
        let payload = json!({"result": {"dataStr": r#"["DOCTYPE","FOOTPRINT","1.8"]
["PAD","e12",0,"",1,"12",9.845,109.25,0,null,["POLY",[-54.681,94.174,"L",-54.681,75.674,79.32,75.674,79.32,94.174,58.06,94.174,58.06,106.174,43.06,106.174,43.06,94.174,32.47,94.174,32.47,106.174,17.47,106.174,17.47,94.174,6.88,94.174,6.88,106.174,-8.12,106.174,-8.12,94.174,-18.71,94.174,-18.71,106.174,-33.71,106.174,-33.71,94.174,-54.681,94.174]],[],0.001,-0.001,0,1,0,1.9685,1.9685,0,0,0]
["PAD","e13",0,"",1,"11",9.845,63.19,0,null,["RECT",181.102,9.842,0],[],0,0,0,1,0,null,null,null,null,0]
["PAD","e14",0,"",1,"10",9.845,21.06,0,null,["RECT",181.102,9.842,0],[],0,0,0,1,0,null,null,null,null,0]
["PAD","e15",0,"",1,"9",9.845,-21.06,0,null,["RECT",181.102,9.842,0],[],0,0,0,1,0,null,null,null,null,0]
["PAD","e16",0,"",1,"8",9.845,-63.19,0,null,["RECT",181.102,9.842,0],[],0,0,0,1,0,null,null,null,null,0]
["PAD","e17",0,"",1,"2",37.679,-84.925,0,null,["POLY",[79.179,-94.425,"L",57.919,-94.425,57.919,-106.425,42.919,-106.425,42.919,-94.425,32.329,-94.425,32.329,-106.425,17.329,-106.425,17.329,-94.425,11.499,-94.425,11.499,-106.425,-3.501,-106.425,-3.821,-75.425,79.179,-75.425,79.179,-94.425]],[],0,-0.001,0,1,0,1.9685,1.9685,0,0,0]
["PAD","e18",0,"",1,"1",-37.68,-84.923,0,null,["POLY",[-20.68,-106.423,"L",-35.68,-106.423,-35.68,-94.423,-54.68,-94.423,-54.68,-75.423,-20.68,-75.423,-20.68,-106.423]],[],0,-0.001,0,1,0,1.9685,1.9685,0,0,0]"#}});
        let library =
            build_pcblib_from_payload(&payload, "DFN-25_L6.0-W4.0_INN100FQ016A", None).unwrap();
        let component = &library.components[0];
        let count = |designator: &str| {
            component
                .pads
                .iter()
                .filter(|pad| pad.designator == designator)
                .count()
        };

        assert_eq!(count("12"), 5);
        assert_eq!(count("2"), 4);
        assert_eq!(count("1"), 2);
        assert_eq!(count("11"), 1);
        assert_eq!(count("10"), 1);
        assert_eq!(count("9"), 1);
        assert_eq!(count("8"), 1);
        assert_eq!(component.pads.len(), 15);
        assert!(component.pads.iter().all(|pad| pad.layer == LAYER_TOP));
        assert!(
            component
                .regions
                .iter()
                .all(|region| region.layer == LAYER_MECHANICAL_9)
        );
        assert_eq!(component.regions.len(), 4);
    }

    #[test]
    fn exports_axis_aligned_poly_pad_as_rectangular_pad() {
        let payload = json!({"result": {"dataStr": r#"["DOCTYPE","FOOTPRINT","1.8"]
["PAD","e8",0,"",1,"1",-28,0.2,0,null,["POLY",[-40.005,9.698,"L",-16.005,9.698,-16.005,-9.302,-40.005,-9.302,-40.005,9.698]],[],-0.005,-0.003,0,1,0,null,null,null,null,0]
["PAD","e9",0,"",1,"2",28,-0.2,0,null,["POLY",[15.995,9.304,"L",39.995,9.304,39.995,-9.696,15.995,-9.696,15.995,9.304]],[],-0.005,0.004,0,1,0,null,null,null,null,0]"#}});
        let library = build_pcblib_from_payload(&payload, "SOD-323", None).unwrap();
        let component = &library.components[0];

        assert_eq!(component.pads.len(), 2);
        assert!(
            component
                .pads
                .iter()
                .all(|pad| pad.shape_top == PAD_SHAPE_RECTANGULAR)
        );
        assert_eq!(component.pads[0].size_top.x, 240_000);
        assert_eq!(component.pads[0].size_top.y, 190_000);
        assert_eq!(component.pads[0].location.x, -280_050);
        assert_eq!(component.pads[0].location.y, 1_980);
        assert_eq!(component.regions.len(), 2);
        assert!(
            component
                .regions
                .iter()
                .filter(|region| region.layer == LAYER_MECHANICAL_9)
                .all(|region| region.outline.len() == 5)
        );
        assert_eq!(component.extended_primitive_information.len(), 0);
    }

    #[test]
    fn recognizes_segmented_usb_c_poly_pad_as_a_rectangle() {
        let payload = json!({"result": {"dataStr": r#"["DOCTYPE","FOOTPRINT","1.8"]
["PAD","e34",0,"",1,"A1B12",-125.98,97.405,0,null,["POLY",[-114.172,71.817,"L",-114.172,122.999,-125.983,122.999,-125.983,122.993,-137.793,122.993,-137.793,71.811,-125.982,71.811,-125.982,71.817,-114.172,71.817]],[],0,0,90,1]"#}});
        let library = build_pcblib_from_payload(&payload, "USB-C", None).unwrap();
        let component = &library.components[0];
        let pad = &component.pads[0];

        assert_eq!(pad.shape_top, PAD_SHAPE_RECTANGULAR);
        assert_eq!(pad.size_top.x, 236_210);
        assert_eq!(pad.size_top.y, 511_880);
        assert_eq!(pad.rotation, 0.0);
        assert_eq!(component.extended_primitive_information.len(), 0);
    }

    #[test]
    fn maps_easyeda_slot_pad_to_altium_slot_drill() {
        let payload = json!({"result": {"dataStr": r#"["DOCTYPE","FOOTPRINT","1.8"]
["PAD","e56",0,"",12,"13",-170.275,71.855,0,["SLOT",59.055,23.622],["OVAL",43.307,78.74],[],0.002,-0.003,90,1,0,1.9689999999999999,1.9689999999999999,0,0,0]"#}});
        let library =
            build_pcblib_from_payload(&payload, "USB-C-SMD_TYPE-C-16PIN-2MD-073", None).unwrap();
        let pad = &library.components[0].pads[0];

        assert_eq!(pad.hole_type, PAD_HOLE_SLOT);
        assert_eq!(pad.hole_size_raw, 236_220);
        assert_eq!(pad.hole_slot_length_raw, 590_550);
        assert_eq!(pad.hole_rotation, 90.0);
    }

    #[test]
    fn preserves_mixed_top_and_bottom_smd_layers() {
        let payload = json!({"result": {"dataStr": r#"["DOCTYPE","FOOTPRINT","1.8"]
["PAD","e1",0,"",2,"3",0.004,100.395,0,null,["RECT",188.976,47.244,0],[],-0.002,0.005,0,1,0,null,null,null,null,0]
["PAD","e30",0,"",1,"1",0.004,-100.385,0,null,["RECT",188.976,47.244,0],[],-0.002,-0.005,0,1,0,null,null,null,null,0]"#}});
        let library = build_pcblib_from_payload(&payload, "SMA-SMD", None).unwrap();
        let pads = &library.components[0].pads;

        assert_eq!(pads.len(), 2);
        assert_eq!(pads[0].designator, "3");
        assert_eq!(pads[0].layer, LAYER_BOTTOM);
        assert_eq!(pads[1].designator, "1");
        assert_eq!(pads[1].layer, LAYER_TOP);
    }

    #[test]
    fn keeps_explicitly_rotated_slot_aligned_with_c42395344_source() {
        let payload = json!({"result": {"dataStr": r#"["DOCTYPE","FOOTPRINT","1.8"]
["PAD","e12",0,"",12,"1",-249.015,0,90,["SLOT",94.488,31.496],["OVAL",55.118,118.11],[],0,0,90,1,0,1.969,1.969,0,0,0]"#}});
        let library = build_pcblib_from_payload(&payload, "SFG026N150I3", None).unwrap();
        let pad = &library.components[0].pads[0];

        assert_eq!(pad.hole_type, PAD_HOLE_SLOT);
        assert_eq!(pad.rotation, 90.0);
        assert_eq!(pad.size_top.x, 551_180);
        assert_eq!(pad.size_top.y, 1_181_100);
        assert_eq!(pad.hole_size_raw, 314_960);
        assert_eq!(pad.hole_slot_length_raw, 944_880);
        assert_eq!(pad.hole_rotation, 90.0);
    }

    #[test]
    fn keeps_dc005_slot_drills_inside_their_rotated_copper() {
        let payload = json!({"result": {"dataStr": r#"["DOCTYPE","FOOTPRINT","1.8"]
["PAD","e17",0,"",12,"1",122.04,92.515,0,["SLOT",145.67,47.244],["OVAL",78.74,181.102],[],0,0,90,1,0,null,null,null,null,0]
["PAD","e18",0,"",12,"2",-122.04,92.525,180,["SLOT",145.67,47.244],["OVAL",78.74,181.102],[],0,0,90,1,0,null,null,null,null,0]
["PAD","e19",0,"",12,"3",3.94,-92.525,0,["SLOT",145.67,47.244],["OVAL",181.102,78.74],[],0,0,0,1,0,null,null,null,null,0]"#}});
        let library = build_pcblib_from_payload(&payload, "DC005", None).unwrap();
        let pads = &library.components[0].pads;

        assert_eq!(pads.len(), 3);
        assert_eq!(pads[0].rotation, 0.0);
        assert_eq!(pads[0].hole_rotation, 90.0);
        assert_eq!(pads[1].rotation, 0.0);
        assert_eq!(pads[1].hole_rotation, 90.0);
        assert_eq!(pads[2].rotation, 0.0);
        assert_eq!(pads[2].hole_rotation, 0.0);
    }

    #[test]
    fn exports_all_dc005_a200_slots_with_canonical_altium_angles() {
        let payload = json!({"result": {"dataStr": r#"["DOCTYPE","FOOTPRINT","1.8"]
["PAD","e15",0,"",12,"1",118.115,91.55,0,["SLOT",122.054,35.434],["OVAL",59.055,149.606],[],0.034,0.004,90,1,0,null,null,null,null,0]
["PAD","e16",0,"",12,"2",-118.115,91.55,180,["SLOT",122.054,35.434],["OVAL",59.055,149.606],[],-0.014,-0.004,90,1,0,null,null,null,null,0]
["PAD","e17",0,"",12,"3",19.685,-91.55,270,["SLOT",102.354,35.434],["OVAL",59.055,133.858],[],-0.034,0.004,90,1,0,null,null,null,null,0]"#}});
        let library = build_pcblib_from_payload(&payload, "DC-005-A200", None).unwrap();
        let pads = &library.components[0].pads;

        assert_eq!(pads.len(), 3);
        assert_eq!((pads[0].rotation, pads[0].hole_rotation), (0.0, 90.0));
        assert_eq!((pads[1].rotation, pads[1].hole_rotation), (0.0, 90.0));
        assert_eq!((pads[2].rotation, pads[2].hole_rotation), (90.0, 90.0));
        assert!(pads.iter().all(|pad| pad.hole_type == PAD_HOLE_SLOT));
        assert!(
            pads.iter()
                .all(|pad| pad.hole_size_raw > 0 && pad.hole_slot_length_raw > 0)
        );
    }

    #[test]
    fn maps_marked_multilayer_fill_circle_to_unplated_alignment_hole() {
        let payload = json!({"result": {"dataStr": r#"["DOCTYPE","FOOTPRINT","1.8"]
["POLY","e2",0,"",13,9.843,["CIRCLE",-113.775,51.375,4.92],0]
["FILL","e54",0,"",12,0.2,0,["CIRCLE",-113.775,51.375,13.78],0]"#}});
        let library =
            build_pcblib_from_payload(&payload, "USB-C-SMD_TYPE-C-16PIN-2MD-073", None).unwrap();
        let component = &library.components[0];
        let pad = &component.pads[0];

        assert_eq!(component.pads.len(), 1);
        assert_eq!(pad.layer, LAYER_MULTI);
        assert!(!pad.is_plated);
        assert_eq!(pad.hole_type, PAD_HOLE_ROUND);
        assert_eq!(pad.hole_size_raw, 275_600);
        assert_eq!(pad.size_top.x, 275_600);
        assert_eq!(component.arcs.len(), 1);
        assert!(
            component
                .tracks
                .iter()
                .filter(|track| track.layer == LAYER_TOP_OVERLAY)
                .count()
                >= 32
        );
    }

    #[test]
    fn maps_unmarked_nested_multilayer_fill_circle_to_multilayer_region() {
        let payload = json!({"result": {"dataStr": r#"["DOCTYPE","FOOTPRINT","1.8"]
["FILL","e55",0,"",12,0.2,0,[["CIRCLE",113.785,51.375,13.78]],0]"#}});
        let library =
            build_pcblib_from_payload(&payload, "USB-C-SMD_TYPE-C-16PIN-2MD-073", None).unwrap();
        let component = &library.components[0];

        assert_eq!(component.pads.len(), 0);
        assert_eq!(component.regions.len(), 1);
        assert!(
            component
                .regions
                .iter()
                .any(|region| region.layer == LAYER_MULTI && region.outline.len() == 32)
        );
    }

    #[test]
    fn maps_document_circle_to_mechanical_arc() {
        let payload = json!({"result": {"dataStr": r#"["DOCTYPE","FOOTPRINT","1.8"]
["POLY","e2",0,"",13,9.843,["CIRCLE",-113.775,51.375,4.92],0]"#}});
        let library =
            build_pcblib_from_payload(&payload, "USB-C-SMD_TYPE-C-16PIN-2MD-073", None).unwrap();
        let component = &library.components[0];
        let arc = &component.arcs[0];

        assert_eq!(component.arcs.len(), 1);
        assert_eq!(arc.layer, LAYER_MECHANICAL_2);
        assert_eq!(arc.radius_raw, 49_200);
        assert_eq!(arc.width_raw, 98_430);
    }

    #[test]
    fn c2765186_exports_two_alignment_hole_markers() {
        let payload = json!({"result": {"dataStr": r#"["DOCTYPE","FOOTPRINT","1.8"]
["POLY","e2",0,"",13,9.843,["CIRCLE",-113.775,51.375,4.92],0]
["POLY","e3",0,"",13,9.843,["CIRCLE",113.785,51.375,4.92],0]
["FILL","e54",0,"",12,0.2,0,["CIRCLE",-113.775,51.375,13.78],0]
["FILL","e55",0,"",12,0.2,0,["CIRCLE",113.785,51.375,13.78],0]"#}});
        let library =
            build_pcblib_from_payload(&payload, "USB-C-SMD_TYPE-C-16PIN-2MD-073", None).unwrap();
        let component = &library.components[0];
        let alignment_pads: Vec<_> = component
            .pads
            .iter()
            .filter(|pad| {
                pad.layer == LAYER_MULTI && !pad.is_plated && pad.hole_size_raw == 275_600
            })
            .collect();
        let alignment_arcs: Vec<_> = component
            .tracks
            .iter()
            .filter(|track| {
                track.layer == LAYER_TOP_OVERLAY
                    && (track.start.x + 1_137_750).abs() < 140_000
                    && (track.start.y - 513_750).abs() < 140_000
            })
            .collect();

        assert_eq!(alignment_pads.len(), 2);
        assert_eq!(alignment_arcs.len(), 32);
        assert!(
            alignment_pads
                .iter()
                .any(|pad| pad.location.x == -1_137_750 && pad.location.y == 513_750)
        );
        assert!(
            alignment_pads
                .iter()
                .any(|pad| pad.location.x == 1_137_850 && pad.location.y == 513_750)
        );
    }

    #[test]
    fn preserves_bga_a1_in_the_source_top_left_quadrant() {
        let payload = json!({"result": {"dataStr": r#"["DOCTYPE","FOOTPRINT","1.8"]
["PAD","a1",0,"",1,"A1",-330.71,330.71,0,null,["ELLIPSE",15.748,15.748],[],0,0,0,1,0,1.9685,1.9685,-3937,-3937,0]
["PAD","ab1",0,"",1,"AB1",-330.71,-330.71,0,null,["ELLIPSE",15.748,15.748],[],0,0,0,1,0,1.9685,1.9685,-3937,-3937,0]"#}});
        let library = build_pcblib_from_payload(&payload, "FCBGA-484", None).unwrap();
        let component = &library.components[0];
        let a1 = component
            .pads
            .iter()
            .find(|pad| pad.designator == "A1")
            .unwrap();
        let ab1 = component
            .pads
            .iter()
            .find(|pad| pad.designator == "AB1")
            .unwrap();

        assert!(a1.location.x < 0);
        assert!(a1.location.y > 0);
        assert!(a1.location.y > ab1.location.y);
        assert_eq!(a1.rotation, 0.0);
    }

    #[test]
    fn normalizes_semicolon_footprint_description() {
        assert_eq!(
            normalize_footprint_description(";UFQFPN-20(3x3);UFQFPN-20;UFQFPN-20_L3.0-W3.0-P0.50"),
            Some("UFQFPN-20(3x3); UFQFPN-20; UFQFPN-20_L3.0-W3.0-P0.50".to_string())
        );
    }

    #[test]
    fn parses_rectangular_r_path_command() {
        let shape = json!(["R", -100.001, 35, 200, 70, 0]);
        let points = parse_path_raw_points(&shape);
        assert_eq!(points.len(), 5);
        assert_eq!(
            points,
            vec![
                RawPoint {
                    x: -100.001,
                    y: 35.0
                },
                RawPoint { x: 99.999, y: 35.0 },
                RawPoint {
                    x: 99.999,
                    y: -35.0
                },
                RawPoint {
                    x: -100.001,
                    y: -35.0
                },
                RawPoint {
                    x: -100.001,
                    y: 35.0
                },
            ]
        );
    }

    #[test]
    fn expands_easyeda_path_arc_commands() {
        let shape = json!([0, 0, "ARC", 180, 10, 0]);
        let points = parse_path_raw_points(&shape);

        assert!(points.len() > 3);
        assert_eq!(points.first(), Some(&RawPoint { x: 0.0, y: 0.0 }));
        assert_eq!(points.last(), Some(&RawPoint { x: 10.0, y: 0.0 }));
        assert!(
            points
                .iter()
                .skip(1)
                .take(points.len().saturating_sub(2))
                .any(|point| point.y.abs() > 1.0)
        );
    }

    #[test]
    fn expands_c41430892_top_overlay_arc_instead_of_chord() {
        let shape = json!([285.274, 177.846, "ARC", 90, 2.486, 460.634]);
        let points = parse_path_raw_points(&shape);

        assert!(points.len() > 3);
        assert_eq!(
            points.first(),
            Some(&RawPoint {
                x: 285.274,
                y: 177.846
            })
        );
        assert_eq!(
            points.last(),
            Some(&RawPoint {
                x: 2.486,
                y: 460.634
            })
        );
        assert!(
            points
                .iter()
                .skip(1)
                .take(points.len().saturating_sub(2))
                .any(|point| point.x > 2.486 && point.x < 285.274 && point.y > 177.846)
        );
    }

    #[test]
    fn keeps_c171434_near_full_circle_centered_on_footprint_origin() {
        let shape = json!([0.1, 157.5, "ARC", 358.98127, 2.9, 157.5]);
        let points = parse_path_raw_points(&shape);

        assert!(points.len() > 32);
        let minimum_x = points
            .iter()
            .map(|point| point.x)
            .fold(f64::INFINITY, f64::min);
        let maximum_x = points
            .iter()
            .map(|point| point.x)
            .fold(f64::NEG_INFINITY, f64::max);
        let minimum_y = points
            .iter()
            .map(|point| point.y)
            .fold(f64::INFINITY, f64::min);
        let maximum_y = points
            .iter()
            .map(|point| point.y)
            .fold(f64::NEG_INFINITY, f64::max);

        assert!((minimum_x + 156.0).abs() < 1.0, "minimum_x={minimum_x}");
        assert!((maximum_x - 159.0).abs() < 1.0, "maximum_x={maximum_x}");
        assert!((minimum_y + 157.5).abs() < 1.0, "minimum_y={minimum_y}");
        assert!((maximum_y - 157.5).abs() < 1.0, "maximum_y={maximum_y}");
    }
}
