//! Use the actual AD primitives as the source of the Allegro pattern, not the
//! independently oriented Standard edition package or an IPC approximation.
use super::allegro::StepTransform;
use crate::{
    error::{AppError, Result},
    kicad::footprint::*,
    pcblib::*,
};
use std::{
    collections::{HashMap, HashSet},
    fs,
    path::Path,
};

pub(super) struct Geometry {
    pub pattern: KiFootprint,
    pub fills: Vec<(&'static str, Vec<(f64, f64)>)>,
}

// The intermediate footprint is Y down, in 10 mil units. SKILL regions and
// circle stroke widths are already in mm, with the Allegro Y axis pointing up.
fn unit(raw: i32) -> f64 {
    f64::from(raw) / 100_000.0
}
fn xy(p: &CoordPoint) -> (f64, f64) {
    (unit(p.x), -unit(p.y))
}
fn silk(layer: u8) -> Option<&'static str> {
    match layer {
        LAYER_TOP_OVERLAY => Some("F.SilkS"),
        LAYER_BOTTOM_OVERLAY => Some("B.SilkS"),
        _ => None,
    }
}

pub(super) fn read(path: &Path) -> Result<Geometry> {
    let rows = fs::read_to_string(path)?;
    parse(&rows)
}
fn parse(rows: &str) -> Result<Geometry> {
    let data = serde_json::json!({"dataStr":rows.trim_start_matches('\u{feff}')});
    let lib = crate::footprint::build_pcblib_from_payload_with_model(&data, "pattern", None)?;
    let part = lib
        .components
        .first()
        .ok_or_else(|| AppError::Other("Empty AD footprint".into()))?;
    let mut pattern = KiFootprint {
        name: part.name.clone(),
        pads: vec![],
        tracks: vec![],
        circles: vec![],
        arcs: vec![],
        texts: vec![],
        lines: vec![],
        model_3d: None,
    };
    let mut fills = Vec::new();
    let mut bounds = (
        f64::INFINITY,
        f64::INFINITY,
        f64::NEG_INFINITY,
        f64::NEG_INFINITY,
    );
    let mut include = |(x, y): (f64, f64), dx: f64, dy: f64| {
        bounds.0 = bounds.0.min(x - dx);
        bounds.1 = bounds.1.min(y - dy);
        bounds.2 = bounds.2.max(x + dx);
        bounds.3 = bounds.3.max(y + dy);
    };
    for p in &part.pads {
        let (pos_x, pos_y) = xy(&p.location);
        let (size_x, size_y) = (unit(p.size_top.x), unit(p.size_top.y));
        let (s, c) = p.rotation.to_radians().sin_cos();
        include(
            (pos_x, pos_y),
            (size_x * c.abs() + size_y * s.abs()) / 2.,
            (size_x * s.abs() + size_y * c.abs()) / 2.,
        );
        let shape = match p.shape_top {
            PAD_SHAPE_ROUND => PadShape::Circle,
            PAD_SHAPE_ROUNDED_RECTANGLE if p.corner_radius_percentage == 100 => PadShape::Oval,
            PAD_SHAPE_ROUNDED_RECTANGLE => PadShape::RoundRect,
            _ => PadShape::Rect,
        };
        let drill = (p.hole_size_raw > 0).then(|| {
            let mut diameter = unit(p.hole_size_raw);
            let width = (p.hole_type == PAD_HOLE_SLOT).then(|| {
                let mut other = unit(p.hole_slot_length_raw);
                if p.hole_rotation.to_radians().cos().abs() > 0.5 {
                    std::mem::swap(&mut diameter, &mut other);
                }
                other
            });
            Drill {
                diameter,
                width,
                offset_x: 0.,
                offset_y: 0.,
            }
        });
        let pad_type = if drill.is_none() {
            PadType::Smd
        } else if p.is_plated {
            PadType::ThroughHole
        } else {
            PadType::NpThroughHole
        };
        pattern.pads.push(KiPad {
            number: p.designator.clone(),
            pad_type,
            shape,
            pos_x,
            pos_y,
            size_x,
            size_y,
            rotation: p.rotation,
            layers: vec![
                if p.layer == LAYER_BOTTOM {
                    "B.Cu"
                } else {
                    "F.Cu"
                }
                .into(),
            ],
            drill,
            polygon: None,
        });
    }
    let mut seen = HashSet::new();
    for t in &part.tracks {
        let Some(layer) = silk(t.layer) else { continue };
        let a = (t.start.x, t.start.y);
        let b = (t.end.x, t.end.y);
        if a == b || !seen.insert((t.layer, t.width_raw, a.min(b), a.max(b))) {
            continue;
        }
        let (start_x, start_y) = xy(&t.start);
        let (end_x, end_y) = xy(&t.end);
        let width = unit(t.width_raw);
        include((start_x, start_y), width / 2., width / 2.);
        include((end_x, end_y), width / 2., width / 2.);
        pattern.lines.push(KiLine {
            start_x,
            start_y,
            end_x,
            end_y,
            width,
            layer: layer.into(),
        });
    }
    for a in &part.arcs {
        let Some(layer) = silk(a.layer) else { continue };
        let (cx, cy) = xy(&a.center);
        let r = unit(a.radius_raw);
        let width = unit(a.width_raw);
        let sweep = (a.end_angle - a.start_angle).rem_euclid(360.);
        if sweep.abs() < 1e-7 {
            include((cx, cy), r + width / 2., r + width / 2.);
            pattern.circles.push(KiCircle {
                center_x: cx,
                center_y: cy,
                end_x: cx + r,
                end_y: cy,
                width: width * 0.254,
                layer: layer.into(),
                fill: false,
            });
        } else {
            let mut pt = |angle: f64| {
                let (s, c) = angle.to_radians().sin_cos();
                let point = (cx + r * c, cy - r * s);
                include(point, width / 2., width / 2.);
                point
            };
            for angle in [0., 90., 180., 270.] {
                if (angle - a.start_angle).rem_euclid(360.) < sweep {
                    pt(angle);
                }
            }
            let (start_x, start_y) = pt(a.start_angle);
            let (mid_x, mid_y) = pt(a.start_angle + sweep / 2.);
            let (end_x, end_y) = pt(a.end_angle);
            pattern.arcs.push(KiArc {
                start_x,
                start_y,
                mid_x,
                mid_y,
                end_x,
                end_y,
                width,
                layer: layer.into(),
            });
        }
    }
    for region in &part.regions {
        if region.outline.len() < 3 || region.kind != 0 || region.is_keepout {
            continue;
        }
        let layers: &[&str] = match region.layer {
            LAYER_TOP_OVERLAY => &["PACKAGE GEOMETRY/SILKSCREEN_TOP"],
            LAYER_BOTTOM_OVERLAY => &["PACKAGE GEOMETRY/SILKSCREEN_BOTTOM"],
            LAYER_TOP => &["ETCH/TOP", "PACKAGE GEOMETRY/PASTEMASK_TOP"],
            LAYER_BOTTOM => &["ETCH/BOTTOM", "PACKAGE GEOMETRY/PASTEMASK_BOTTOM"],
            LAYER_TOP_SOLDER => &["PACKAGE GEOMETRY/SOLDERMASK_TOP"],
            LAYER_BOTTOM_SOLDER => &["PACKAGE GEOMETRY/SOLDERMASK_BOTTOM"],
            _ => continue,
        };
        let mut points = Vec::new();
        for p in &region.outline {
            let (x, y) = xy(p);
            include((x, y), 0., 0.);
            points.push((x * 0.254, -y * 0.254));
        }
        for &layer in layers {
            fills.push((layer, points.clone()));
        }
    }
    // Courtyard drives reference text clearance only, never the silk itself.
    if bounds.0.is_finite() {
        let (x1, y1, x2, y2) = (bounds.0 - 1., bounds.1 - 1., bounds.2 + 1., bounds.3 + 1.);
        for (start_x, start_y, end_x, end_y) in [
            (x1, y1, x2, y1),
            (x2, y1, x2, y2),
            (x2, y2, x1, y2),
            (x1, y2, x1, y1),
        ] {
            pattern.lines.push(KiLine {
                start_x,
                start_y,
                end_x,
                end_y,
                width: 0.,
                layer: "F.CrtYd".into(),
            });
        }
    }
    Ok(Geometry { pattern, fills })
}

// Register the Standard-edition STEP against matching numbered Pro lands.
// A rigid fit cannot accidentally turn a reflected package into a rotation.
pub(super) fn register(
    source: &KiFootprint,
    target: &KiFootprint,
    model: &mut StepTransform,
) -> bool {
    fn unique(fp: &KiFootprint) -> HashMap<&str, Option<(f64, f64)>> {
        let mut out = HashMap::new();
        for pad in &fp.pads {
            if pad.number.is_empty() || pad.pad_type == PadType::NpThroughHole {
                continue;
            }
            out.entry(pad.number.as_str())
                .and_modify(|p| *p = None)
                .or_insert(Some((pad.pos_x * 0.254, -pad.pos_y * 0.254)));
        }
        out
    }
    let a = unique(source);
    let b = unique(target);
    let pairs: Vec<_> = target
        .pads
        .iter()
        .filter_map(|p| {
            let n = p.number.as_str();
            Some(((*a.get(n)?)?, (*b.get(n)?)?))
        })
        .collect();
    if pairs.len() < 2 {
        return false;
    }
    let n = pairs.len() as f64;
    let mut cx = 0.;
    let mut cy = 0.;
    let mut tx = 0.;
    let mut ty = 0.;
    for &((x, y), (u, v)) in &pairs {
        cx += x / n;
        cy += y / n;
        tx += u / n;
        ty += v / n;
    }
    let mut dot = 0.;
    let mut cross = 0.;
    for &((x, y), (u, v)) in &pairs {
        dot += (x - cx) * (u - tx) + (y - cy) * (v - ty);
        cross += (x - cx) * (v - ty) - (y - cy) * (u - tx);
    }
    if dot.hypot(cross) < 1e-9 {
        return false;
    }
    let mut turn = cross.atan2(dot).to_degrees();
    let quadrant = (turn / 90.).round() * 90.;
    if (turn - quadrant).abs() < 0.05 {
        turn = quadrant;
    }
    let (s, c) = turn.to_radians().sin_cos();
    let map = |x: f64, y: f64| {
        (
            tx + (x - cx) * c - (y - cy) * s,
            ty + (x - cx) * s + (y - cy) * c,
        )
    };
    for ((x, y), (u, v)) in pairs {
        let (x, y) = map(x, y);
        if (x - u).hypot(y - v) > 0.08 {
            return false;
        }
    }
    let (x, y) = map(model.offset[0], model.offset[1]);
    model.offset[0] = x;
    model.offset[1] = y;
    model.rotation[2] = (model.rotation[2] + turn).rem_euclid(360.);
    true
}
#[cfg(test)]
mod tests {
    use super::*;
    const SAMPLE: &str = r#"["PAD","e23",0,"",1,"5",75,102.36,0,["ROUND",0,0],["OVAL",23.15,70.866],[],0,0.007,90,1,0,2,2,0,0,0]
["PAD","e24",0,"",2,"6",25,102.36,90,null,["RECT",23.15,70.866,0],[],0,0,90,1,0,2,2,0,0,0]
["PAD","e25",0,"",1,"1",-75,-102.36,0,null,["OVAL",23.15,70.866],[],0,0,90,1,0,2,2,0,0,0]
["POLY","e6",0,"",3,5.906,[-99.457,-59.898,"L",99.457,-59.898],0]
["POLY","e7",0,"",3,5.906,[-81.4,-59.898,"L",-99.457,-59.898],0]
["POLY","e8",0,"",3,5.906,[110,-59.898,"L",120,-59.898],0]
["POLY","e21",0,"",3,11.811,["CIRCLE",-75,-40,5.91],0]
["POLY","e22",0,"",3,5.906,[-99.457,-17.141,"ARC",180,-99.457,17.673],0]"#;
    #[test]
    fn pro_preserves_side_width_marker_and_clearance() {
        let g = parse(SAMPLE).unwrap();
        let fp = &g.pattern;
        assert_eq!(fp.pads.len(), 3);
        assert_eq!(fp.pads[1].layers, ["B.Cu"]);
        assert_eq!(fp.pads[1].rotation, 90.);
        assert_eq!(fp.pads[0].shape, PadShape::Oval);
        assert_eq!(fp.pads[1].shape, PadShape::Rect);
        assert_eq!(fp.circles.len(), 1);
        assert_eq!(
            fp.lines
                .iter()
                .filter(|l| l.layer == "F.SilkS"
                    && (l.start_y - l.end_y).abs() < 1e-9
                    && (l.start_y - 5.9898).abs() < 1e-6)
                .count(),
            2
        );
        let out = super::super::allegro::build_with_outline(fp, "part", "U", None, Some(&g)).script;
        assert!(out.contains("\"5\" 1.9050 2.5999 0.0000"));
        assert!(out.contains("\"1\" -1.9050 -2.5999 0.0000"));
        assert!(out.contains("seex_line(\"PACKAGE GEOMETRY/SILKSCREEN_TOP\" 0.1500"));
        assert!(out.contains("seex_circle(\"PACKAGE GEOMETRY/SILKSCREEN_TOP\" 0.3000"));
        assert!(out.contains("'RECTANGLE"));
        assert!(!out.contains("'ROUNDED_RECTANGLE"));
    }
    #[test]
    fn step_follows_land_numbers_not_array_order_or_mirroring() {
        let fp = parse(SAMPLE).unwrap().pattern;
        let mut other = fp.clone();
        other.pads.reverse();
        for p in &mut other.pads {
            (p.pos_x, p.pos_y) = (p.pos_y + 1., -p.pos_x + 2.);
        }
        let mut model = StepTransform {
            rotation: [0., 0., 15.],
            offset: [1., 2., 3.],
        };
        assert!(register(&fp, &other, &mut model));
        assert!((model.rotation[2] - 105.).abs() < 1e-6);
        assert!((model.offset[0] + 1.746).abs() < 1e-6);
        assert!((model.offset[1] - 0.492).abs() < 1e-6);
        assert_eq!(model.offset[2], 3.);
        for p in &mut other.pads {
            p.pos_x *= -1.;
        }
        assert!(!register(&fp, &other, &mut model));
    }
}
