# CRDITO net colors v1. Data only; never evaluate requests as commands.
namespace eval ::crditoNetColors {
    variable root [file join $::env(LOCALAPPDATA) LCSC2AD NetColors]
    variable last {}
    variable timer
    if {[info exists timer]} {after cancel $timer}
}

proc ::crditoNetColors::name {object} {
    set buf [DboTclHelper_sMakeCString]
    try {
        set result [$object GetName $buf]
        catch {$result -delete}
        return [DboTclHelper_sGetConstCharPtr $buf]
    } finally {DboTclHelper_sDeleteCString $buf}
}

proc ::crditoNetColors::pages {design scope status} {
    if {$scope eq "page"} {
        set page [GetActivePage]
        if {$page in {NULL 0 {}}} {error NO_PAGE}
        return [list $page]
    }
    set result {}
    set views [$design NewViewsIter $status $::IterDefs_SCHEMATICS]
    try {
        while {[set view [$views NextView $status]] ne "NULL"} {
            set schematic [DboViewToDboSchematic $view]
            set iter [$schematic NewPagesIter $status]
            try {
                while {[set page [$iter NextPage $status]] ne "NULL"} {lappend result $page}
            } finally {delete_DboSchematicPagesIter $iter}
        }
    } finally {delete_DboLibViewsIter $views}
    if {![llength $result]} {error NO_PAGE}
    return $result
}

# Group by exact electrical name. Read fresh handles for each request.
proc ::crditoNetColors::scan {pages status} {
    set nets {}
    set buf [DboTclHelper_sMakeCString]
    try {
        foreach page $pages {
            set iter [$page NewWiresIter $status]
            try {
                while {[set wire [$iter NextWire $status]] ne "NULL"} {
                    set result [$wire GetNetName $buf]
                    set failed [$result Failed]
                    $result -delete
                    if {$failed} continue
                    set net [DboTclHelper_sGetConstCharPtr $buf]
                    if {$net eq ""} continue
                    if {[regexp {[\t\r\n]} $net]} {error BAD_NAME}
                    set color [$wire GetColor $status]
                    if {[$status Failed]} {error READ_FAILED}
                    dict lappend nets $net [list $page $wire $color]
                }
            } finally {delete_DboPageWiresIter $iter}
        }
    } finally {DboTclHelper_sDeleteCString $buf}
    return $nets
}

proc ::crditoNetColors::setWire {wire color status} {
    set result [$wire SetColor $color]
    set failed [$result Failed]
    $result -delete
    if {$failed || [$wire GetColor $status] != $color || [$status Failed]} {error WRITE_FAILED}
}

proc ::crditoNetColors::run {request} {
    variable last
    set fields [split [string trimright $request "\r\n"] "\n"]
    lassign $fields id scope prior count
    if {$scope ni {page design} || ![regexp {^[a-f0-9]{32}$} $id] ||
        ![regexp {^(0|[1-9][0-9]{0,5})$} $count] || [llength $fields] != $count+4} {error INVALID}
    if {[info exists ::crditoPlacement::sequence] && $::crditoPlacement::sequence ne {}} {error PLACING}
    set design [GetActivePMDesign]
    if {$design in {NULL 0 {}}} {error NO_PAGE}
    set status [DboState]
    try {
        set pages [pages $design $scope $status]
        set title [file tail [name $design]]
        if {$scope eq "page"} {append title " / [name [lindex $pages 0]]"}
        set context [list $scope $design $title $pages]
        set nets [scan $pages $status]
        if {$count} {
            if {![llength $last] || $prior ne [lindex $last 0] || $context ne [lindex $last 1]} {error STALE}
            if {[llength [info commands ::capGetIsSchematicEditingDisabled]] && [::capGetIsSchematicEditingDisabled]} {error LOCKED}
            set updates {}
            set affected {}
            foreach line [lrange $fields 4 end] {
                if {![regexp {^([1-9][0-9]*) ([0-9]+)$} $line -> key color] || $color > 47 ||
                    ![dict exists [lindex $last 2] $key]} {error INVALID}
                lassign [dict get [lindex $last 2] $key] net before
                if {![dict exists $nets $net] || $before ne [dict get $nets $net]} {error STALE}
                if {$color == 0} {set color $::DboValue_DEFAULT_OBJECT_COLOR}
                foreach entry $before {
                    lassign $entry page wire old
                    if {[$page IsObjLocked] || [$wire IsObjLocked]} {error LOCKED}
                    if {$old != $color} {
                        lappend updates [list $wire $old $color]
                        dict set affected $page 1
                    }
                }
            }
            set undo {}
            try {
                foreach change $updates {
                    lassign $change wire old color
                    lappend undo [list $wire $old]
                    setWire $wire $color $status
                }
                foreach page [dict keys $affected] {
                    set result [$page MarkModified]
                    catch {$result -delete}
                }
                set nets [scan $pages $status]
            } on error {msg} {
                set failed 0
                foreach change [lreverse $undo] {
                    lassign $change wire old
                    if {[catch {setWire $wire $old $status}]} {set failed 1}
                }
                if {$failed} {error PARTIAL}
                error $msg
            } finally {catch {::ZoomRedraw}}
        }
        set text "$id\nD\t$title\n"
        set index 0
        set rows {}
        dict for {net entries} $nets {
            incr index
            dict set rows $index [list $net $entries]
            set color [lindex $entries 0 2]
            foreach entry $entries {if {[lindex $entry 2] ne $color} {set color -1;break}}
            if {$color == $::DboValue_DEFAULT_OBJECT_COLOR} {set color 0}
            append text "N\t$index\t$color\t[llength $entries]\t$net\n"
        }
        set last [list $id $context $rows]
        return "${text}END"
    } finally {$status -delete}
}

proc ::crditoNetColors::poll {} {
    variable root
    set req [file join $root capture.req]
    if {![file exists $req]} return
    if {abs([clock seconds]-[file mtime $req]) > 8} {file delete $req;return}
    set f [open $req r]
    try {set data [read $f 16777216]} finally {close $f}
    file delete $req
    set id [lindex [split $data "\n"] 0]
    if {![regexp {^[a-f0-9]{32}$} $id]} return
    if {[catch {run $data} result]} {
        set message [string map [list "\t" " " "\n" " " "\r" " "] $result]
        set result "$id\nERR\t$message\nEND"
    }
    set f [open [file join $root capture.reply] w]
    try {
        fconfigure $f -encoding utf-8 -translation lf
        puts $f $result
    } finally {close $f}
}

proc ::crditoNetColors::tick {} {
    variable timer
    catch {poll}
    set timer [after 200 ::crditoNetColors::tick]
}
if {[llength [info commands ::GetActivePage]] || [info exists ::DboSession_s_pDboSession]} {
    set ::crditoNetColors::timer [after 300 ::crditoNetColors::tick]
}
