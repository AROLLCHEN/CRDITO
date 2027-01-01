# CRDITO Capture placement bridge v9. Request fields are data, never Tcl source.
namespace eval ::crditoPlacement {
    variable timer
    if {[info exists timer]} {after cancel $timer}
    variable watchdog
    if {[info exists watchdog]} {after cancel $watchdog}
    variable polling 0
    variable root [file join $::env(LOCALAPPDATA) LCSC2AD capture [pid]]
    variable session "[pid]-[clock clicks]-recover1-insert1-singlepkg1-safeunits1-local1-chain4-units2"
    variable last 0
    variable sequence {}
    variable single {}
    variable inserted {}
    variable unitCache {}
    variable nativeBusy 0
}

proc ::crditoPlacement::writeRecord {path text} {
    set f [open "$path.tmp" w]
    fconfigure $f -encoding utf-8 -translation lf
    set code [catch {puts -nonewline $f $text} msg]
    close $f
    if {$code} {error $msg}
    file rename -force "$path.tmp" $path
}

# Read the actual devices rather than guessing from a symbol name or the
# number of preview pages. A homogeneous package can share a single drawing.
proc ::crditoPlacement::devices {lib name} {
    variable unitCache
    set key [list $lib $name [file size $lib] [file mtime $lib]]
    if {[dict exists $unitCache $key]} {return [dict get $unitCache $key]}
    set db [::DboTclHelper_sCreateSession]
    set st [::DboState]
    set path [::DboTclHelper_sMakeCString [file normalize $lib]]
    set label [::DboTclHelper_sMakeCString $name]
    set value [::DboTclHelper_sMakeCString]
    set units {}
    try {
        set olb [$db GetLib $path $st]
        if {$olb in {{} NULL 0}} {error INVALID_LIBRARY}
        set pkg [$olb GetPackage $label $st]
        if {$pkg in {{} NULL 0}} {error INVALID_PART}
        set it [$pkg NewDevicesIter $st]
        for {set d [$it NextDevice $st]} {$d ne "NULL"} {set d [$it NextDevice $st]} {
            $d GetDesignator $value
            lappend units [::DboTclHelper_sGetConstCharPtr $value]
        }
        if {[llength $units] > 1} {
            foreach unit $units {
                if {[string trim $unit] eq ""} {error INVALID_UNIT_DESIGNATORS}
                ::DboTclHelper_sSetCString $value $unit
                set resolved [$pkg GetDevice $value $st]
                if {$resolved in {{} NULL 0} || [$st Failed]} {error INVALID_UNIT_DESIGNATORS}
            }
        }
    } finally {
        if {[info exists it]} {
            catch {::delete_DboPackageDevicesIter $it}
            catch {$it -delete}
        }
        if {[info exists olb] && $olb ni {{} NULL 0}} {catch {$db RemoveLib $olb}}
        ::DboTclHelper_sDeleteSession $db
        foreach buf [list $path $label $value] {::DboTclHelper_sDeleteCString $buf}
        $st -delete
    }
    if {![llength $units]} {error INVALID_PART}
    set unitCache [dict create $key $units]
    return $units
}

# A real insertion changes the page instance set. Remember IDs only, never
# keep Dbo instance pointers alive across command/undo boundaries.
proc ::crditoPlacement::instances {page {before {}}} {
    set st [::DboState]
    set ids {}
    set added {}
    try {
        set it [$page NewPartInstsIter $st]
        for {set obj [$it NextPartInst $st]} {$obj ne "NULL"} {set obj [$it NextPartInst $st]} {
            set id [$obj GetId $st]
            dict set ids $id 1
            if {$before eq "" || [dict exists [dict get $before ids] $id]} {continue}
            set inst [::DboPartInstToDboPlacedInst $obj]
            if {$inst in {{} NULL 0}} {continue}
            set pkg [$inst GetPackage $st]
            set device [$inst GetDevice $st]
            if {$pkg in {{} NULL 0} || $device in {{} NULL 0}} {continue}
            set buf [::DboTclHelper_sMakeCString]
            try {
                $pkg GetName $buf
                set name [::DboTclHelper_sGetConstCharPtr $buf]
                $device GetDesignator $buf
                set unit [::DboTclHelper_sGetConstCharPtr $buf]
                $obj GetReference $buf
                set ref [::DboTclHelper_sGetConstCharPtr $buf]
                $inst GetSourceLibName $buf
                set lib [::DboTclHelper_sGetConstCharPtr $buf]
                lappend added [list $name $unit $ref $lib]
            } finally {
                ::DboTclHelper_sDeleteCString $buf
            }
        }
        return [dict create ids $ids count [$page GetPartInstCount $st] added $added]
    } finally {
        if {[info exists it]} {
            catch {::delete_DboPagePartInstsIter $it}
            catch {$it -delete}
        }
        $st -delete
    }
}

# Keep a bounded set of confirmed request IDs. A second placement must not
# erase the first receipt before the desktop has read it.
proc ::crditoPlacement::confirm {id} {
    variable root
    variable inserted
    if {$id in $inserted} {return}
    set next [lrange [linsert $inserted 0 $id] 0 31]
    writeRecord [file join $root inserted] [join $next "\n"]
    set inserted $next
}

# PlaceNew can return while the symbol is still attached to the cursor.
# Passively check the page without ending or driving the native command.
proc ::crditoPlacement::checkSingle {} {
    variable single
    if {$single eq ""} {return}
    foreach key {page id lib name snapshot deadline} {set $key [dict get $single $key]}
    if {[clock seconds] >= $deadline || [::GetActivePage] ne $page} {set single {}; return}
    set st [::DboState]
    try {set count [$page GetPartInstCount $st]} finally {$st -delete}
    if {$count == [dict get $snapshot count]} {return}
    set now [instances $page $snapshot]
    foreach item [dict get $now added] {
        lassign $item actual device reference source
        if {[string equal -nocase $name $actual] &&
            ($source eq "" || [string equal -nocase [file normalize $source] [file normalize $lib]])} {
            confirm $id
            break
        }
    }
    set single {}
}

proc ::crditoPlacement::traceUnit {event} {
    variable sequence
    variable root
    if {$sequence eq ""} {return}
    # Keep only the current request. No paths, schematic contents or key data.
    catch {
        set out [open [file join $root last-sequence.log] [expr {$event eq "queued" ? "w" : "a"}]]
        try {
            puts $out "[clock milliseconds] [dict get $sequence id] [lindex [dict get $sequence units] 0] $event"
        } finally {close $out}
    }
}

proc ::crditoPlacement::scheduleMount {} {
    variable sequence
    if {$sequence eq ""} {return}
    dict set sequence phase queued
    after idle [list ::crditoPlacement::mount [dict get $sequence id] [lindex [dict get $sequence units] 0]]
}

# PlacePartEx can run a nested, repeating placement loop. Never invoke it
# from poll: the response and next timer must both exist before it starts.
proc ::crditoPlacement::mount {id unit} {
    variable sequence
    variable nativeBusy
    if {$sequence eq "" || [dict get $sequence id] ne $id ||
        [lindex [dict get $sequence units] 0] ne $unit || [dict get $sequence phase] ne "queued"} {return}
    if {$nativeBusy} {return}
    if {[catch {mountCurrent $unit} err]} {
        # EndPlace may unwind the previous PlacePartEx with an error even
        # after that device was committed. Do not cancel its successor.
        if {$sequence ne "" && [dict get $sequence id] eq $id &&
            [lindex [dict get $sequence units] 0] eq $unit && [dict get $sequence phase] ne "settling"} {
            finish "ERROR $err"
        }
    }
}

proc ::crditoPlacement::mountCurrent {unit} {
    variable sequence
    variable root
    variable nativeBusy
    if {[string trim $unit] eq ""} {error INVALID_UNIT_DESIGNATORS}
    if {![stillActive]} {return}
    foreach key {id lib name ref page} {set $key [dict get $sequence $key]}
    if {![catch {$page IsObjLocked} locked] && $locked eq "1"} {error PAGE_LOCKED}
    if {[llength [info commands ::capGetIsSchematicEditingDisabled]] && [::capGetIsSchematicEditingDisabled]} {
        error PAGE_LOCKED
    }
    set keys {}
    set values {}
    # Use Capture's device designator field; the package name stays unchanged.
    # If a real base reference was assigned on the first click, keep it.
    if {$ref ne "" && [string first "?" $ref] < 0} {
        set keys [list "Part Reference"]
        set values [list $ref]
    }
    # The timer can confirm the previous insertion before its button-up
    # reaches the command callback. A press belongs to this mount only.
    dict set sequence pressed 0
    dict set sequence phase watching
    writeRecord [file join $root sequence] "$id\nACTIVE\n$unit"
    traceUnit mounting
    set nativeBusy 1
    try {
        set result [::PlacePartEx $lib $name $unit 0 $keys $values]
        if {$sequence ne "" && [dict get $sequence id] eq $id} {
            traceUnit [expr {$result eq "0" ? "command-returned-zero" : "command-returned"}]
        }
    } finally {
        set nativeBusy 0
        if {$sequence ne "" && [dict get $sequence phase] eq "queued"} {scheduleMount}
    }
}

proc ::crditoPlacement::finish {status} {
    variable sequence
    variable root
    if {$sequence eq ""} {return}
    set id [dict get $sequence id]
    traceUnit $status
    set sequence {}
    writeRecord [file join $root sequence] "$id\n$status"
}

proc ::crditoPlacement::stillActive {} {
    variable sequence
    variable root
    if {$sequence eq ""} {return 0}
    set id [dict get $sequence id]
    if {[::GetActivePage] ne [dict get $sequence page]} {traceUnit page-changed; finish STOPPED; return 0}
    if {[clock seconds] >= [dict get $sequence deadline]} {traceUnit timeout; finish STOPPED; return 0}
    set stop [file join $root "stop-$id"]
    if {[file exists $stop]} {
        catch {file delete $stop}
        traceUnit escape
        finish STOPPED
        catch {::EndPlace}
        return 0
    }
    return 1
}

# Capture's schematic command-complete event is also delivered inside its
# repeat loop. Do not bind a global mouse handler or unregister other add-ins.
proc ::crditoPlacement::needsCommand {command} {
    variable sequence
    variable last
    # A cancelled timer cannot repair itself. Re-arm on the next schematic
    # event as well, without doing any placement or Dbo work in this predicate.
    if {[clock seconds] - $last > 3} {catch {ensureTick}}
    return [expr {$command in {OnLButtonDown OnLButtonUp OnRButtonUp} && $sequence ne "" &&
        [dict get $sequence phase] eq "watching"}]
}

proc ::crditoPlacement::commandComplete {command} {
    variable sequence
    if {![needsCommand $command]} {return}
    if {[catch {stillActive} active]} {finish "ERROR $active"; return}
    if {!$active} {return}
    if {$command eq "OnRButtonUp"} {
        finish STOPPED
        catch {::EndPlace}
        return
    }
    if {$command eq "OnLButtonDown"} {
        dict set sequence pressed 1
        traceUnit button-down
        return
    }
    if {![dict get $sequence pressed]} {
        # An orphan release is not a request to EndPlace. Capture may also
        # deliver only button-up, so still check for a real, matching instance.
        traceUnit unpaired-button-up
        if {[catch {advance} err]} {finish "ERROR $err"}
        return
    }
    dict set sequence pressed 0
    # EndPlace may itself commit the instance or pump another UI event.
    # Guard reentry and require a verified insertion before queuing the next gate.
    traceUnit button-up
    dict set sequence phase releasing
    if {[catch {::EndPlace} reason]} {finish "ERROR $reason"; return}
    if {$sequence eq ""} {return}
    dict set sequence phase settling
    dict set sequence settleUntil [expr {[clock milliseconds]+1500}]
    if {[catch {advance} err]} {finish "ERROR $err"}
}

proc ::crditoPlacement::advance {} {
    variable sequence
    if {![stillActive] || [dict get $sequence phase] ni {watching settling}} {return}
    set settling [expr {[dict get $sequence phase] eq "settling"}]
    foreach key {id page lib name units ref snapshot} {set $key [dict get $sequence $key]}
    set st [::DboState]
    try {set count [$page GetPartInstCount $st]} finally {$st -delete}
    if {$count == [dict get $snapshot count]} {
        if {$settling && [clock milliseconds] >= [dict get $sequence settleUntil]} {
            finish "ERROR INSERT_NOT_CONFIRMED"
        }
        return
    }
    set now [instances $page $snapshot]
    set added [dict get $now added]
    if {[llength $added] != 1} {traceUnit ambiguous-insertion; finish STOPPED; return}
    lassign [lindex $added 0] actual device reference source
    if {![string equal -nocase $name $actual] || $device ne [lindex $units 0] ||
        ($source ne "" && ![string equal -nocase [file normalize $source] [file normalize $lib]])} {
        traceUnit unmatched-instance
        finish STOPPED
        return
    }
    traceUnit confirmed
    catch {confirm $id}
    dict set sequence phase releasing
    if {$ref eq ""} {set ref $reference}
    set units [lrange $units 1 end]
    if {!$settling} {::EndPlace}
    if {![llength $units]} {finish COMPLETE; return}
    dict set sequence snapshot $now
    dict set sequence units $units
    dict set sequence ref $ref
    dict set sequence deadline [expr {[clock seconds] + 180}]
    scheduleMount
}

# The session that owns an open library is the only safe writer. Never close a
# user's library, save pending edits, or overwrite a name that already exists.
proc ::crditoPlacement::appendOpen {lib name staged} {
    variable unitCache
    if {[file tail $staged] ne "result.olb" ||
        ![string match "crdito-olb-*" [file tail [file dirname $staged]]] ||
        ![string equal -nocase [file normalize [file dirname [file dirname $staged]]] [file normalize $::env(TEMP)]] ||
        ![file isfile $staged] || ![file isfile $lib] ||
        ![string equal -nocase [file extension $lib] ".olb"]} {error INVALID_LIBRARY}
    set db $::DboSession_s_pDboSession
    DboSession -this $db
    set st [DboState]
    set srcPath [DboTclHelper_sMakeCString [file normalize $staged]]
    set dstPath [DboTclHelper_sMakeCString [file normalize $lib]]
    set label [DboTclHelper_sMakeCString $name]
    try {
        set dst [$db GetOpenLib $dstPath $st]
        if {$dst in {NULL 0 {}} || [$st Failed]} {error LIBRARY_BUSY}
        if {[$dst IsModified $st] || [$st Failed]} {error LIBRARY_DIRTY}
        set check [DboState]
        try {
            if {[$dst GetPackage $label $check] ni {NULL 0 {}}} {error SYMBOL_EXISTS}
        } finally {$check -delete}
        set src [$db GetLib $srcPath $st]
        if {$src in {NULL 0 {}} || [$st Failed]} {error INVALID_LIBRARY}
        set part [$src GetPackage $label $st]
        if {$part in {NULL 0 {}} || [$st Failed]} {error INVALID_PART}
        set added [$dst CopyPackageAll $part $label $st]
        if {$added in {NULL 0 {}} || [$st Failed]} {error LIBRARY_ADD_FAILED}
        # Marking the entire library for save advances every package timestamp
        # and makes unchanged parts appear newer than the design cache.
        set marked [$dst SavePackageAll $added]
        try {
            if {[$marked Failed]} {error LIBRARY_SAVE_FAILED}
        } finally {$marked -delete}
        set saved [$db SaveLib $dst]
        try {
            if {[$saved Failed] || [$dst IsModified $st]} {error LIBRARY_SAVE_FAILED}
        } finally {$saved -delete}
        set unitCache {}
    } finally {
        if {[info exists src] && $src ni {NULL 0 {}}} {catch {$db RemoveLib $src}}
        foreach buf [list $srcPath $dstPath $label] {DboTclHelper_sDeleteCString $buf}
        $st -delete
    }
}

proc ::crditoPlacement::place {lib name id start {staged ""} {design ""}} {
    variable sequence
    if {![file isfile $lib] || ![string equal -nocase [file extension $lib] ".olb"] ||
        [file pathtype $lib] ne "absolute" || $name eq ""} {error INVALID_PART}
    if {[catch {set page [::GetActivePage]}] || $page in {{} NULL 0}} {
        if {[catch {
            set frame [::DboTclHelper_sGetConstCharPtr [::capGetMostRecentSchFrameID]]
            ::ui::SchematicActivate $frame
            set page [::GetActivePage]
        }] || $page in {{} NULL 0}} {error NO_ACTIVE_PAGE}
    }
    if {[llength [info commands ::capGetIsSchematicEditingDisabled]] && [::capGetIsSchematicEditingDisabled]} {
        error PAGE_LOCKED
    }
    if {![catch {$page IsObjLocked} locked] && $locked eq "1"} {error PAGE_LOCKED}
    if {$design ne "" && ![string equal -nocase [file normalize $design] [file normalize [designPath]]]} {error DESIGN_CHANGED}
    if {$staged ne ""} {appendOpen $lib $name $staged}
    set units [devices $lib $name]
    # A single device is normally unlettered. Multi-device packages must
    # identify every device before the first native placement is scheduled.
    if {[llength $units] > 1} {
        set seen {}
        foreach unit $units {
            set key [string toupper [string trim $unit]]
            if {$key eq "" || [dict exists $seen $key]} {error INVALID_UNIT_DESIGNATORS}
            dict set seen $key 1
        }
    }
    if {$start < 1 || $start > [llength $units]} {error UNIT_NOT_FOUND}
    catch {::EndPlace}
    catch {::UnSelectAll}
    if {[llength $units] > 1} {
        if {![llength [info commands ::PlacePartEx]]} {error NO_PLACE_PART_EX}
        set units [lrange $units [expr {$start-1}] end]
        set snapshot [instances $page]
        set sequence [dict create id $id page $page lib $lib name $name units $units ref "" \
            deadline [expr {[clock seconds]+180}] snapshot $snapshot]
        variable root
        writeRecord [file join $root sequence] "$id\nACTIVE\n[lindex $units 0]"
        traceUnit queued
        scheduleMount
        return "STARTED\nMULTI"
    }
    if {![llength [info commands ::PlaceNew]]} {error NO_PLACE_NEW}
    variable single
    set snapshot [instances $page]
    if {[catch {::PlaceNew $lib $name 0} result]} {
        if {![regexp -nocase {wrong # args|wrong number of arguments} $result]} {error $result}
        set result [::PlaceNew $lib $name]
    }
    if {[string is boolean -strict $result] && !$result} {return CANCELLED}
    set single [dict create id $id page $page lib $lib name $name snapshot $snapshot deadline [expr {[clock seconds]+180}]]
    catch {checkSingle}
    return STARTED
}

proc ::crditoPlacement::designPath {} {
    set design [::GetActivePMDesign]
    if {$design in {{} NULL 0}} {return ""}
    set buf [::DboTclHelper_sMakeCString]
    set path ""
    catch {
        $design GetName $buf
        set path [::DboTclHelper_sGetConstCharPtr $buf]
    }
    catch {::DboTclHelper_sDeleteCString $buf}
    if {[file pathtype $path] ne "absolute" || ![string equal -nocase [file extension $path] ".dsn"]} {return ""}
    return $path
}

proc ::crditoPlacement::poll {} {
    variable root
    variable session
    variable single
    variable last
    set now [clock seconds]
    if {$now != $last} {
        file mkdir $root
        set design ""
        catch {set design [designPath]}
        variable previousDesign
        if {![info exists previousDesign] || $previousDesign ne $design || ![file exists [file join $root design]]} {
            writeRecord [file join $root design] $design
            set previousDesign $design
        }
        writeRecord [file join $root ready] $session
        set last $now
    }
    if {$single ne "" && [catch {checkSingle}]} {set single {}}
    set pending [file join $root request]
    if {![file exists $pending]} {
        if {[catch {advance} err]} {finish "ERROR $err"}
        return
    }
    set claimed [file join $root processing]
    file rename -force $pending $claimed
    set f [open $claimed r]
    fconfigure $f -encoding utf-8 -translation lf
    set fields [split [read $f 32768] "\n"]
    close $f
    file delete $claimed
    if {[llength $fields] ni {5 6 8}} {return}
    lassign $fields target id expiry path name start staged design
    if {[llength $fields] == 5} {set start 1}
    if {![regexp {^[1-9][0-9]{0,4}$} $start]} {return}
    if {$target ne $session || ![regexp {^[0-9a-f]{32}$} $id] ||
        ![string is wideinteger -strict $expiry] || $expiry < $now || $expiry > $now + 10} {return}
    set single {}
    finish STOPPED
    if {[catch {place $path $name $id $start $staged $design} status]} {set status "ERROR $status"}
    writeRecord [file join $root response] "$id\n$status"
}

proc ::crditoPlacement::ensureTick {} {
    variable timer
    variable watchdog
    if {![info exists timer] || [catch {after info $timer}]} {
        set timer [after 100 ::crditoPlacement::tick]
    }
    if {![info exists watchdog] || [catch {after info $watchdog}]} {
        set watchdog [after 2000 ::crditoPlacement::ensureTick]
    }
}

proc ::crditoPlacement::tick {} {
    variable timer
    variable root
    variable polling
    # A native command can pump a nested Tcl loop. Keep a single timer armed,
    # but never consume another request while a previous poll is on the stack.
    set timer [after 100 ::crditoPlacement::tick]
    if {$polling} {return}
    set polling 1
    try {
        if {[catch {poll} err]} {
            catch {writeRecord [file join $root last-poll-error.log] "[clock seconds] $err"}
        }
    } finally {set polling 0}
}
if {[llength [info commands ::PlaceNew]] || [info exists ::DboSession_s_pDboSession]} {
    if {[llength [info commands ::RegisterAction]] && ![info exists ::crditoPlacement::listening]} {
        if {![catch {::RegisterAction "_cdnOrSchViewCmdComplete" "::crditoPlacement::needsCommand" "" \
                "::crditoPlacement::commandComplete" ""}]} {
            set ::crditoPlacement::listening 1
        }
    }
    ::crditoPlacement::ensureTick
}
