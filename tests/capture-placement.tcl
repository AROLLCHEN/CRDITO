# Run with Cadence's tclsh; no real Capture design is modified.
proc RegisterAction {action predicate shortcut callback context} {
    if {$action ne "_cdnOrSchViewCmdComplete"} {error "wrong hook"}
    set ::predicate $predicate
    set ::callback $callback
}
proc PlaceNew {lib name flag} {lappend ::calls [list $lib $name $flag]; return 1}
source [file join [file dirname [info script]] .. src Lcsc2Ad.App Cadence crditoPlacement.tcl]
after cancel $::crditoPlacement::timer
after cancel $::crditoPlacement::watchdog
set ::crditoPlacement::root [file join $::env(TEMP) crdito-capture-test-[pid]-[clock clicks]]
proc GetActivePage {} {return $::page}
set units {A}
set pageCount 1
set placed {}
proc ::crditoPlacement::devices {lib name} {return $::units}
proc ::crditoPlacement::instances {page {before {}}} {
    return [dict create count $::pageCount added $::placed]
}
set nativeResult 1
set ending 0
proc EndPlace {} {
    set ::ending 1
    after idle {set ::ending 0}
}
proc PlacePartEx {lib name unit flag keys values} {
    if {$::ending} {error "mount before EndPlace settled"}
    lappend ::calls [list $name $unit $keys $values]
    return $::nativeResult
}
proc DboState {} {return status}
proc status {method} {}
proc active {method args} {
    if {$method eq "GetPartInstCount"} {return $::pageCount}
    return 0
}
proc drop {unit ref {pkg ""}} {
    if {$pkg eq ""} {set pkg $::name}
    incr ::pageCount
    set ::placed [list [list $pkg $unit $ref $::olb]]
    ::crditoPlacement::poll
    update idletasks
}
set calls {}
set page NULL
set id [string repeat a 32]
set name {QFN $1; [x]}
set olb [file join $::crditoPlacement::root {test [a].olb}]
proc request {session seconds {start ""}} {
    set path [file join $::crditoPlacement::root request]
    set reply [file join $::crditoPlacement::root response]
    file delete $reply
    set fields [list $session $::id [expr {[clock seconds]+$seconds}] $::olb $::name]
    if {$start ne ""} {lappend fields $start}
    ::crditoPlacement::writeRecord $path [join $fields "\n"]
    ::crditoPlacement::poll
    update idletasks
    if {![file exists $reply]} {return ""}
    set f [open $reply r]
    set value [read $f]
    close $f
    return $value
}
try {
    ::crditoPlacement::poll
    close [open $olb w]
    set session $::crditoPlacement::session
    set ::crditoPlacement::last 0
    $predicate OnMouseMove
    set recovered $::crditoPlacement::timer
    $predicate OnMouseMove
    if {$recovered ne $::crditoPlacement::timer} {error "more than one recovery timer"}
    after cancel $recovered
    set wait 0
    after 2450 {set wait 1}
    vwait wait
    if {$::crditoPlacement::last == 0 || [llength $calls]} {error "watchdog did not restore heartbeat cleanly"}
    after info $::crditoPlacement::timer
    after info $::crditoPlacement::watchdog
    after cancel $::crditoPlacement::timer
    after cancel $::crditoPlacement::watchdog
    puts "PASS: command hook and watchdog recover missing timers without replay"
    if {[request $session 5] ne "$id\nERROR NO_ACTIVE_PAGE"} {error "no page"}
    set page active
    if {[request $session -1] ne "" || [request stale 5] ne ""} {error "stale"}
    if {[request $session 5] ne "$id\nSTARTED"} {error "no start"}
    ::crditoPlacement::poll
    if {$calls ne [list [list $olb $name 0]]} {error "duplicate or substituted call"}
    puts "PASS: page guard, expiry, session, literal symbol, exactly one PlaceNew"
    if {[llength $::crditoPlacement::inserted]} {error "cursor alone counted as an insertion"}
    drop A U99 Other
    if {[llength $::crditoPlacement::inserted]} {error "other part counted as this insertion"}
    set id [string repeat b 32]
    request $session 5
    set page other
    ::crditoPlacement::poll
    set page active
    drop A U99
    if {[llength $::crditoPlacement::inserted]} {error "changed page counted"}
    set id [string repeat c 32]
    request $session 5
    incr pageCount
    set placed [list [list $name A U99 [file join $::crditoPlacement::root wrong.olb]]]
    ::crditoPlacement::poll
    if {[llength $::crditoPlacement::inserted]} {error "different library counted"}
    set id [string repeat d 32]
    request $session 5
    drop "" U100
    set firstId $id
    if {$::crditoPlacement::inserted ne $firstId} {error "missing single receipt"}
    set id [string repeat e 32]
    puts "PASS: confirmed single placement only, rejects cursor, page, name and source mismatch"
    set calls {}
    foreach units [list [list "" ""] [list A ""] [list " " B] [list A a]] {
        if {[request $session 5 1] ne "$id\nERROR INVALID_UNIT_DESIGNATORS" ||
            [llength $calls] || $::crditoPlacement::sequence ne ""} {error "unsafe native placement: $units"}
    }
    set units [list ""]
    if {[request $session 5 1] ne "$id\nSTARTED" || [llength $calls]!=1} {error "single unlettered part blocked"}
    puts "PASS: blank and duplicate multi-unit designators blocked, single unlettered device allowed"
    set calls {}
    set units {A B C}
    set nativeResult 0
    set first [request $session 5 1]
    if {$first ne "$id\nSTARTED\nMULTI"} {error "no unit start: $first"}
    ::crditoPlacement::poll
    if {$calls ne [list [list $name A {} {}]]} {error "advanced before click: $calls"}
    drop A U17
    if {$::crditoPlacement::inserted ne [list $id $firstId]} {error "receipt lost during fast switch"}
    ::crditoPlacement::poll
    drop B U17
    drop C U17
    if {$::crditoPlacement::inserted ne [list $id $firstId]} {error "duplicate multi-unit receipt"}
    if {$calls ne [list [list $name A {} {}] [list $name B {{Part Reference}} U17] [list $name C {{Part Reference}} U17]] ||
        $::crditoPlacement::sequence ne ""} {error "wrong multi-unit sequence: $calls"}
    set calls {}
    request $session 5 2
    if {$calls ne [list [list $name B {} {}]]} {error "did not start at B"}
    close [open [file join $::crditoPlacement::root stop-$id] w]
    drop B U71
    if {[llength $calls] != 1 || $::crditoPlacement::sequence ne ""} {error "Esc failed"}
    if {[request $session 5 4] ne "$id\nERROR UNIT_NOT_FOUND"} {error "invalid unit accepted"}
    set calls {}
    request $session 5
    drop A U2 "unrelated"
    if {[llength $calls] != 1 || $::crditoPlacement::sequence ne ""} {error "wrong package advanced"}
    request $session 5 1
    set page NULL
    ::crditoPlacement::poll
    if {[llength $calls] != 2 || $::crditoPlacement::sequence ne ""} {error "page change advanced"}
    puts "PASS: A-B-C, common reference, selected B, cancel, invalid unit, unrelated insertion, page change"

    # Recorded ordering: A ends on button-up; B is already present when
    # the timer fires. Its button-up arrives after C has mounted.
    set page active
    set calls {}
    set units {A B C D}
    request $session 5 1
    $callback OnLButtonDown
    $callback OnLButtonUp
    drop A U8
    $callback OnLButtonDown
    drop B U8
    if {[lindex $calls end 1] ne "C"} {error "C not mounted after B"}
    $callback OnLButtonUp
    if {$ending || [dict get $::crditoPlacement::sequence phase] ne "watching"} {
        error "late release from B interrupted C"
    }
    # A duplicate release cannot close C either.
    $callback OnLButtonUp
    ::crditoPlacement::poll
    if {$ending || [llength $calls] != 3} {error "duplicate release consumed C"}
    $callback OnLButtonDown
    $callback OnLButtonUp
    if {!$ending} {error "paired release failed to end native repeat"}
    drop C U8
    drop D U8
    if {[lmap call $calls {lindex $call 1}] ne {A B C D} || $::crditoPlacement::sequence ne ""} {
        error "unexpected call order: $calls"
    }
    puts "PASS: late B release and repeat release leave C armed; exactly A B C D"

    # Some Capture modes only report mouse-up. It must not force a commit,
    # but a matching object already visible in the Dbo snapshot is sufficient.
    set calls {}
    set units {A B}
    request $session 5 1
    $callback OnLButtonUp
    if {$ending} {error "unpaired release cancelled A"}
    incr ::pageCount
    set ::placed [list [list $name A U8 $olb]]
    $callback OnLButtonUp
    update idletasks
    if {[lmap call $calls {lindex $call 1}] ne {A B}} {error "lost up-only insertion"}
    close [open [file join $::crditoPlacement::root stop-$id] w]
    ::crditoPlacement::poll
    if {$::crditoPlacement::sequence ne ""} {error "Esc ignored after unpaired release"}
    puts "PASS: up-only callback requires a verified instance, Esc cancels next unit"

    # Some Capture commands do not update GetPartInstCount until EndPlace.
    set page active
    set calls {}
    set units {A B}
    request $session 5 1
    if {![$predicate OnLButtonUp] || [$predicate OnMouseMove]} {error "event filter"}
    if {![$predicate OnLButtonDown]} {error "press not observed"}
    $callback OnLButtonDown
    $callback OnLButtonUp
    $callback OnLButtonUp
    if {[llength $calls] != 1} {error "advance before insertion"}
    drop A U71
    if {[llength $calls] != 2 || [lindex $calls 1 1] ne "B"} {error "missing B after delayed commit"}
    $callback OnRButtonUp
    if {$::crditoPlacement::sequence ne "" || [$predicate OnLButtonUp]} {error "still armed after cancel"}
    puts "PASS: end native repeat before commit, ignore reentry, wait for confirmed A, cancel B"

    # A native repeat loop may not return until EndPlace, even after the
    # first click. Only the bridge timer can interrupt this vwait.
    set page active
    set units {A B}
    set calls {}
    set nested 0
    set done 0
    proc EndPlace {} {
        set ::released 1
        set ::ending 1
        after idle {set ::ending 0}
    }
    proc commit {unit} {
        incr ::pageCount
        set ::placed [list [list $::name $unit U9 $::olb]]
    }
    proc PlacePartEx {lib name unit flag keys values} {
        if {$::nested || $::ending} {error "native reentry"}
        set ::nested 1
        lappend ::calls $unit
        set ::released 0
        after 15 [list commit $unit]
        set guard [after 1400 {set ::released -1}]
        vwait ::released
        after cancel $guard
        set ::nested 0
        if {$::released == -1} {set ::done -1; error "still stuck repeating $unit"}
        if {$unit eq "B"} {set ::done 1}
        return 0
    }
    set path [file join $::crditoPlacement::root request]
    ::crditoPlacement::writeRecord $path [join [list $session $id [expr {[clock seconds]+5}] $olb $name 1] "\n"]
    set guard [after 3500 {set ::done -2}]
    ::crditoPlacement::tick
    vwait ::done
    after cancel $guard
    after cancel $::crditoPlacement::timer
    if {$done != 1 || $calls ne {A B} || $::crditoPlacement::sequence ne ""} {
        error "repeat-loop failure: $done / $calls / $::crditoPlacement::sequence"
    }
    puts "PASS: blocked repeat command, separate idle dispatch, exactly A then B, no duplicate A"
} finally {
    file delete -force $::crditoPlacement::root
}
