use std::path::PathBuf;

use clap::{ArgAction, Parser, Subcommand};

#[derive(Debug, Parser)]
#[command(name = "npnp")]
#[command(version)]
#[command(about = "Normalize Pin Net Pad (npnp) - Pure Rust LCEDA downloader and bundle exporter")]
pub struct Cli {
    /// Show ready-to-run example commands
    #[arg(long, global = true, action = ArgAction::SetTrue)]
    pub prompt: bool,

    #[command(subcommand)]
    pub command: Option<Commands>,
}

#[derive(Debug, Subcommand)]
pub enum Commands {
    /// Search components by keyword
    Search {
        /// Search keyword, e.g. C8755 or TYPE-C
        keyword: String,
        /// Maximum result rows to print
        #[arg(long, default_value_t = 20)]
        limit: usize,
    },
    /// Search by keyword and download STEP by result index
    DownloadStep {
        keyword: String,
        #[arg(long, default_value_t = 1)]
        index: usize,
        #[arg(long, default_value = "step")]
        output: PathBuf,
        #[arg(long)]
        force: bool,
    },
    /// Search by keyword and download OBJ/MTL by result index
    DownloadObj {
        keyword: String,
        #[arg(long, default_value_t = 1)]
        index: usize,
        #[arg(long, default_value = "obj")]
        output: PathBuf,
        #[arg(long)]
        force: bool,
    },
    /// Export EasyEDA symbol / footprint JSON sources only
    ExportSource {
        keyword: String,
        #[arg(long, default_value_t = 1)]
        index: usize,
        #[arg(long, default_value = "easyeda_src")]
        output: PathBuf,
        #[arg(long)]
        force: bool,
    },
    /// Export a pure Rust Altium schematic library (.SchLib)
    #[command(name = "export-schlib")]
    ExportSchlib {
        keyword: String,
        #[arg(long, default_value_t = 1)]
        index: usize,
        #[arg(long, default_value = "schlib")]
        output: PathBuf,
        /// Use English product metadata from lcsc.com for SchLib parameters/description
        #[arg(long)]
        lcsc_english: bool,
        #[arg(long)]
        force: bool,
    },
    /// Export a SchLib from a local EasyEDA dataStr source. This retains multi-part symbols.
    #[command(name = "export-schlib-source")]
    ExportSchlibSource {
        /// EasyEDA symbol dataStr file (one JSON element per line)
        #[arg(long)]
        input: PathBuf,
        /// Altium component name to assign to the generated symbol
        #[arg(long, allow_hyphen_values = true)]
        component_name: String,
        /// PCB footprint model name stored in the schematic implementation link
        #[arg(long, allow_hyphen_values = true)]
        footprint_model_name: Option<String>,
        /// PcbLib file name stored in the schematic implementation link
        #[arg(long, allow_hyphen_values = true)]
        footprint_library_file: Option<String>,
        /// Component description written to the Altium library and Description parameter
        #[arg(long, allow_hyphen_values = true)]
        description: Option<String>,
        /// UTF-8 JSON object containing schematic parameter names and values
        #[arg(long)]
        metadata_json: Option<PathBuf>,
        /// Show the default component designator in the generated SchLib
        #[arg(long, value_parser = clap::value_parser!(bool))]
        show_designator: Option<bool>,
        /// Show the default component comment in the generated SchLib
        #[arg(long, value_parser = clap::value_parser!(bool))]
        show_comment: Option<bool>,
        /// Show pin names in the generated SchLib
        #[arg(long, value_parser = clap::value_parser!(bool))]
        show_pin_names: Option<bool>,
        /// Show pin numbers in the generated SchLib
        #[arg(long, value_parser = clap::value_parser!(bool))]
        show_pin_numbers: Option<bool>,
        #[arg(long, default_value = "schlib")]
        output: PathBuf,
        #[arg(long)]
        force: bool,
    },
    /// Export a pure Rust Altium PCB footprint library (.PcbLib)
    #[command(name = "export-pcblib")]
    ExportPcblib {
        keyword: String,
        #[arg(long, default_value_t = 1)]
        index: usize,
        #[arg(long, default_value = "pcblib")]
        output: PathBuf,
        #[arg(long)]
        force: bool,
    },
    /// Export a PcbLib from a local EasyEDA footprint dataStr source
    #[command(name = "export-pcblib-source")]
    ExportPcblibSource {
        /// EasyEDA footprint dataStr file (one JSON element per line)
        #[arg(long)]
        input: PathBuf,
        /// Altium footprint name to assign to the generated library component
        #[arg(long, allow_hyphen_values = true)]
        component_name: String,
        /// Optional STEP model embedded in the generated PcbLib
        #[arg(long)]
        step: Option<PathBuf>,
        /// EasyEDA Pro 3D Model Transform metadata for the supplied STEP model
        #[arg(long, allow_hyphen_values = true)]
        model_transform: Option<String>,
        #[arg(long, default_value = "pcblib")]
        output: PathBuf,
        #[arg(long)]
        force: bool,
    },
    /// Export a pure-Rust input bundle: sources + STEP + manifest
    Bundle {
        keyword: String,
        #[arg(long, default_value_t = 1)]
        index: usize,
        #[arg(long, default_value = "bundle")]
        output: PathBuf,
        #[arg(long)]
        force: bool,
    },
    /// Batch export Altium libraries from a text file of LCSC IDs
    Batch {
        #[arg(long, short = 'i', value_name = "FILE")]
        input: PathBuf,
        #[arg(long, default_value = "batch")]
        output: PathBuf,
        #[arg(long)]
        schlib: bool,
        #[arg(long)]
        pcblib: bool,
        #[arg(long)]
        full: bool,
        #[arg(long)]
        merge: bool,
        #[arg(long)]
        append: bool,
        #[arg(long)]
        library_name: Option<String>,
        #[arg(long, default_value_t = 4)]
        parallel: usize,
        #[arg(long)]
        continue_on_error: bool,
        /// Use English product metadata from lcsc.com for SchLib parameters/description
        #[arg(long)]
        lcsc_english: bool,
        #[arg(long)]
        force: bool,
    },
    /// Export the exact post-conversion Altium primitives used by the desktop preview
    #[command(name = "export-preview-source")]
    ExportPreviewSource {
        /// EasyEDA symbol dataStr file (one JSON element per line)
        #[arg(long)]
        symbol: PathBuf,
        /// EasyEDA footprint dataStr file (one JSON element per line)
        #[arg(long)]
        footprint: PathBuf,
        /// Component name assigned to the converted preview scene
        #[arg(long)]
        component_name: String,
        /// JSON file to write
        #[arg(long, default_value = "preview-scene.json")]
        output: PathBuf,
        #[arg(long)]
        force: bool,
    },
    /// Merge locally generated libraries into one persistent SchLib/PcbLib pair
    #[command(name = "merge-local")]
    MergeLocal {
        /// Existing unified SchLib. Omit together with --existing-pcblib for the first import.
        #[arg(long, requires = "existing_pcblib")]
        existing_schlib: Option<PathBuf>,
        /// Existing unified PcbLib. Omit together with --existing-schlib for the first import.
        #[arg(long, requires = "existing_schlib")]
        existing_pcblib: Option<PathBuf>,
        /// Incoming SchLib containing one or more components
        #[arg(long)]
        incoming_schlib: PathBuf,
        /// Incoming PcbLib containing the matching footprints
        #[arg(long)]
        incoming_pcblib: PathBuf,
        /// Restrict cross-project reuse to one verified symbol and its footprint.
        #[arg(long, requires = "select_footprint")]
        select_symbol: Option<String>,
        #[arg(long, requires = "select_symbol")]
        select_footprint: Option<String>,
        /// Honor an explicit placement name instead of matching by geometry.
        #[arg(long, requires = "select_footprint")]
        prefer_named_pattern: bool,
        /// Destination unified SchLib
        #[arg(long)]
        output_schlib: PathBuf,
        /// Destination unified PcbLib
        #[arg(long)]
        output_pcblib: PathBuf,
        /// Replace components with the same LCSC identity or library name
        #[arg(long)]
        replace: bool,
    },
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_prompt_without_subcommand() {
        let cli = Cli::try_parse_from(["npnp", "--prompt"]).expect("prompt flag should parse");
        assert!(cli.prompt);
        assert!(cli.command.is_none());
    }

    #[test]
    fn parses_search_command_with_optional_subcommand_field() {
        let cli =
            Cli::try_parse_from(["npnp", "search", "C2040"]).expect("search command should parse");
        assert!(!cli.prompt);
        let Some(Commands::Search { keyword, limit }) = cli.command else {
            panic!("expected search command");
        };
        assert_eq!(keyword, "C2040");
        assert_eq!(limit, 20);
    }

    #[test]
    fn parses_lcsc_english_schlib_flag() {
        let cli = Cli::try_parse_from(["npnp", "export-schlib", "C2927505", "--lcsc-english"])
            .expect("export-schlib command should parse");
        let Some(Commands::ExportSchlib { lcsc_english, .. }) = cli.command else {
            panic!("expected export-schlib command");
        };
        assert!(lcsc_english);
    }

    #[test]
    fn parses_source_library_commands_with_explicit_link_names() {
        let cli = Cli::try_parse_from([
            "npnp",
            "export-schlib-source",
            "--input",
            "symbol.jsonl",
            "--component-name",
            "XC7A200T_C1521826",
            "--footprint-model-name",
            "FCBGA_484_C1521826",
            "--footprint-library-file",
            "XC7A200T_C1521826.PcbLib",
        ])
        .expect("source SchLib command should parse");
        let Some(Commands::ExportSchlibSource {
            footprint_model_name,
            footprint_library_file,
            ..
        }) = cli.command
        else {
            panic!("expected export-schlib-source command");
        };
        assert_eq!(footprint_model_name.as_deref(), Some("FCBGA_484_C1521826"));
        assert_eq!(
            footprint_library_file.as_deref(),
            Some("XC7A200T_C1521826.PcbLib")
        );

        let cli = Cli::try_parse_from([
            "npnp",
            "export-pcblib-source",
            "--input",
            "footprint.jsonl",
            "--component-name",
            "FCBGA_484_C1521826",
            "--step",
            "model.step",
            "--model-transform",
            "251.969,255.906,0,90,0,0,0.0005,0,0",
        ])
        .expect("source PcbLib command should parse");
        let Some(Commands::ExportPcblibSource {
            component_name,
            step,
            model_transform,
            ..
        }) = cli.command
        else {
            panic!("expected export-pcblib-source command");
        };
        assert_eq!(component_name, "FCBGA_484_C1521826");
        assert_eq!(step, Some(PathBuf::from("model.step")));
        assert_eq!(
            model_transform.as_deref(),
            Some("251.969,255.906,0,90,0,0,0.0005,0,0")
        );
    }

    #[test]
    fn parses_exact_preview_source_command() {
        let cli = Cli::try_parse_from([
            "npnp",
            "export-preview-source",
            "--symbol",
            "symbol.jsonl",
            "--footprint",
            "footprint.jsonl",
            "--component-name",
            "C2040",
            "--output",
            "preview.json",
            "--force",
        ])
        .expect("preview source command should parse");
        let Some(Commands::ExportPreviewSource {
            symbol,
            footprint,
            component_name,
            output,
            force,
        }) = cli.command
        else {
            panic!("expected export-preview-source command");
        };
        assert_eq!(symbol, PathBuf::from("symbol.jsonl"));
        assert_eq!(footprint, PathBuf::from("footprint.jsonl"));
        assert_eq!(component_name, "C2040");
        assert_eq!(output, PathBuf::from("preview.json"));
        assert!(force);
    }

    #[test]
    fn source_exports_accept_values_that_begin_with_a_hyphen() {
        let cli = Cli::try_parse_from([
            "npnp",
            "export-schlib-source",
            "--input",
            "symbol.jsonl",
            "--component-name",
            "-7SERIES",
            "--footprint-model-name",
            "-FCBGA-484",
            "--description",
            "- 7 series FPGA",
        ])
        .expect("hyphen-prefixed source SchLib values should parse");
        let Some(Commands::ExportSchlibSource {
            component_name,
            footprint_model_name,
            description,
            ..
        }) = cli.command
        else {
            panic!("expected source SchLib command");
        };
        assert_eq!(component_name, "-7SERIES");
        assert_eq!(footprint_model_name.as_deref(), Some("-FCBGA-484"));
        assert_eq!(description.as_deref(), Some("- 7 series FPGA"));

        let cli = Cli::try_parse_from([
            "npnp",
            "export-pcblib-source",
            "--input",
            "footprint.jsonl",
            "--component-name",
            "-FCBGA-484",
            "--model-transform",
            "100,100,0,0,0,0,-1.5,0,0",
        ])
        .expect("hyphen-prefixed model transform should parse");
        let Some(Commands::ExportPcblibSource {
            component_name,
            model_transform,
            ..
        }) = cli.command
        else {
            panic!("expected source PcbLib command");
        };
        assert_eq!(component_name, "-FCBGA-484");
        assert_eq!(model_transform.as_deref(), Some("100,100,0,0,0,0,-1.5,0,0"));
    }

    #[test]
    fn parses_local_library_merge_command() {
        let cli = Cli::try_parse_from([
            "npnp",
            "merge-local",
            "--incoming-schlib",
            "incoming.SchLib",
            "--incoming-pcblib",
            "incoming.PcbLib",
            "--output-schlib",
            "LCSC2AD.SchLib",
            "--output-pcblib",
            "LCSC2AD.PcbLib",
            "--replace",
        ])
        .expect("merge-local command should parse");
        let Some(Commands::MergeLocal { replace, .. }) = cli.command else {
            panic!("expected merge-local command");
        };
        assert!(replace);
    }
}
