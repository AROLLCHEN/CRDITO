;; CRDITO net colors v3. Per-editor channel; requests carry only numeric IDs.
;; All database handles are acquired inside the callback and discarded on return.
unless(boundp('crditoColorRoot)
  crditoColorRoot = strcat(getShellEnvVar("LOCALAPPDATA") "/LCSC2AD/NetColors")
)
crditoColorLast = nil

procedure(crditoColorLine(port)
  let((line)
    if(gets(line port) then car(parseString(line "\n\r")) else nil)
  )
)

procedure(crditoColorIndex(net)
  let((index)
    index = axlIsCustomColored(net)
    cond((null(index) 0) (fixp(index) index) (t -1))
  )
)

;; Keep only copper stack members. PIN and VIA CLASS also contain non-copper masks.
procedure(crditoColorLayers()
  let((result path layer)
    foreach(sub axlGetParam("paramLayerGroup:ETCH")->groupMembers
      layer = axlLayerGet(strcat("ETCH/" sub))
      when(layer && layer->isEtch
        foreach(family list("ETCH" "PIN" "VIA CLASS" "PLAN")
          path = strcat(family "/" sub)
          layer = car(errset(axlLayerGet(path) nil))
          when(layer && fixp(layer->color) && layer->color > 0
            result = cons(list(path layer->color) result)
          )
        )
      )
    )
    reverse(result)
  )
)

procedure(crditoColorLayerSet(path code)
  let((layer)
    layer = axlLayerGet(path)
    layer->color = code
    axlLayerSet(layer)
    axlLayerGet(path)->color == code
  )
)

procedure(crditoColorSet(net code)
  if(stringp(net) then
    crditoColorLayerSet(net code)
  else
    if(code == 0 then axlClearObjectCustomColor(net) else axlCustomColorObject(net code))
    crditoColorIndex(net) == code
  )
)

procedure(crditoColorWrite(changes isLayer)
  prog((done failed undoFailed)
    foreach(change changes
      unless(failed
        done = cons(change done)
        unless(car(errset(crditoColorSet(car(change) cadr(change)) t))
          failed = t
        )
      )
    )
    when(failed
      foreach(change done
        unless(car(errset(crditoColorSet(car(change) caddr(change)) t))
          undoFailed = t
        )
      )
      return(if(undoFailed then "PARTIAL" else "WRITE_FAILED"))
    )
    unless(isLayer axlDBDisplayControl('customColorEnabled t))
    axlVisibleUpdate(t)
    axlFlushDisplay()
    return(nil)
  )
)

procedure(crditoColorRequest(port output token)
  prog((scope before count board boardName limit byName previous rows row fields key code
        netName netId updated color lastData seen old failure rgb idx nets colors layers background isLayer)
    scope = crditoColorLine(port)
    before = crditoColorLine(port)
    count = atoi(crditoColorLine(port))
    unless((scope == "board" || scope == "layers" || scope == "whole") && count >= 0 && count <= 999999 return("INVALID"))
    board = axlDBGetDesign()
    unless(board && axlDesignType('board) == "LAYOUT" return("NO_BOARD"))
    boardName = axlGetDrawingName()
    unless(boardName return("NO_BOARD"))
    limit = axlColorGet('count)
    nets = board->nets
    layers = crditoColorLayers()
    background = axlColorGet('background)
    isLayer = (scope == "layers")
    when(scope == "whole" && (count != length(nets) || count == 0) return("STALE"))
    when(count > 0
      unless(crditoColorLast && before == car(crditoColorLast) &&
             boardName == cadr(crditoColorLast) && count <= if(isLayer then length(layers) else length(nets)) &&
             layers == nth(4 crditoColorLast) && background == nth(5 crditoColorLast)
        return("STALE")
      )
      foreach(info layers
        unless(axlColorGet(cadr(info)) == cadddr(crditoColorLast)[cadr(info)] return("STALE"))
      )
      previous = caddr(crditoColorLast)
      byName = makeTable('crditoNets nil)
      seen = makeTable('crditoSeen nil)
      unless(isLayer foreach(net nets byName[net->name] = net))
      for(i 1 count
        fields = parseString(crditoColorLine(port) " ")
        unless(length(fields) == 2 && rexMatchp("^[0-9]+$" car(fields)) &&
               rexMatchp("^[0-9]+$" cadr(fields)) return("INVALID"))
        key = atoi(car(fields))
        code = atoi(cadr(fields))
        unless(key > 0 && code >= 0 && code <= limit && !seen[key] return("INVALID"))
        seen[key] = t
        if(isLayer then
          unless(key <= length(layers) && code > 0 return("INVALID"))
          lastData = nth(key - 1 layers)
          netId = car(lastData)
          old = cadr(lastData)
        else
          lastData = previous[key]
          unless(lastData return("STALE"))
          netName = car(lastData)
          netId = byName[netName]
          unless(netId return("STALE"))
          old = crditoColorIndex(netId)
          unless(old == cadr(lastData) && old >= 0 return("STALE"))
        )
        when(code > 0 && (!cadddr(crditoColorLast)[code] || axlColorGet(code) != cadddr(crditoColorLast)[code]) return("STALE"))
        unless(old == code updated = cons(list(netId code old) updated))
      )
      failure = crditoColorWrite(updated isLayer)
      when(failure return(failure))
      when(isLayer layers = crditoColorLayers())
      nets = board->nets
    )
    fprintf(output "D\t%s\n" boardName)
    rows = makeTable('crditoColorRows nil)
    colors = makeTable('crditoColorPalette nil)
    for(i 1 limit
      rgb = axlColorGet(i)
      when(rgb
        colors[i] = rgb
        fprintf(output "C\t%d\t%d\t%d\t%d\n" i car(rgb) cadr(rgb) caddr(rgb))
      )
    )
    idx = 0
    fprintf(output "B\t%d\t%d\t%d\n" car(background) cadr(background) caddr(background))
    foreach(info layers
      idx = idx + 1
      fprintf(output "L\t%d\t%d\t%s\n" idx cadr(info) car(info))
    )
    idx = 0
    foreach(net nets
      idx = idx + 1
      color = crditoColorIndex(net)
      rows[idx] = list(net->name color)
      fprintf(output "N\t%d\t%d\t1\t%s\n" idx color net->name)
    )
    crditoColorLast = list(token boardName rows colors layers background)
    return(nil)
  )
)

procedure(crditoColorPoll()
  prog((file port output token answer)
    file = strcat(crditoColorBase() ".req")
    unless(isFile(file) return(nil))
    when(abs(stringToTime(getCurrentTime()) - fileTimeModified(file)) > 8
      deleteFile(file)
      return(nil)
    )
    port = infile(file)
    unless(port return(nil))
    token = crditoColorLine(port)
    unless(token && strlen(token) == 32 && rexMatchp("^[a-f0-9]+$" token)
      close(port)
      deleteFile(file)
      return(nil)
    )
    output = outfile(strcat(crditoColorBase() ".reply"))
    unless(output close(port) return(nil))
    fprintf(output "%s\n" token)
    answer = errset(crditoColorRequest(port output token) t)
    close(port)
    deleteFile(file)
    if(answer then
      when(car(answer) fprintf(output "ERR\t%s\n" car(answer)))
    else
      fprintf(output "ERR\tAPI_ERROR\n")
    )
    fprintf(output "END\n")
    close(output)
    return(t)
  )
)

procedure(crditoColorTick(win timer elapsed)
  unless(crditoColorBusy
    crditoColorBusy = t
    errset(crditoColorAnnounce() nil)
    errset(crditoColorPoll() t)
    crditoColorBusy = nil
  )
)
;; The PID is obtained from this editor, never from an incoming request.
procedure(crditoColorBase()
  sprintf(nil "%s/pcb-%d" crditoColorRoot ipcGetPid())
)

procedure(crditoColorAnnounce()
  let((name out path)
    name = when(axlDBGetDesign() && axlDesignType('board) == "LAYOUT" axlGetDrawingName())
    path = strcat(crditoColorBase() ".info")
    unless(name == crditoColorDrawing
      crditoColorLast = nil
      crditoColorDrawing = nil
      when(isFile(path) deleteFile(path))
    )
    when(name && (!crditoColorDrawing || !isFile(path))
      out = outfile(path)
      when(out
        fprintf(out "%d\n%s\nEND\n" ipcGetPid() name)
        close(out)
        crditoColorDrawing = name
      )
    )
  )
)

procedure(crditoColorClosed(event)
  let((file)
    crditoColorLast = nil
    crditoColorDrawing = nil
    file = strcat(crditoColorBase() ".info")
    when(isFile(file) errset(deleteFile(file) nil))
  )
  t
)

procedure(crditoColorOpened(event)
  crditoColorLast = nil
  crditoColorDrawing = nil
  when(boundp('crditoColorTimer) && crditoColorTimer
    errset(axlUIWTimerRemove(crditoColorTimer) nil)
  )
  crditoColorTimer = car(errset(axlUIWTimerAdd(nil 250 nil 'crditoColorTick) t))
  errset(crditoColorAnnounce() t)
  t
)

crditoColorBusy = nil
crditoColorDrawing = nil
unless(boundp('crditoColorTest) && crditoColorTest
  unless(boundp('crditoColorHooks) && crditoColorHooks
    crditoColorHooks = axlTriggerSet('open 'crditoColorOpened)
    axlTriggerSet('close 'crditoColorClosed)
    axlTriggerSet('exit 'crditoColorClosed)
  )
  crditoColorOpened(nil)
)
