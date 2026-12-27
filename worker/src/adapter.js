const session = {
    region: "", raids: [], selected: [], scanning: false, live: false,
    code: undefined, date: undefined, current: null, master: null, parts: [],
    history: false, includeHistory: false, director: false, wipes: false,
    zones: [], pulls: [], combat: false, currentZone: "", dutyZones: new Set(),
    split: false, pending: null, jobs: new Map(), lastZone: "", awaitParty: null, partyWait: null
};

// Newer parser bundles ignore messages whose source is not window.parent.
let pendingReply = null;
window.parent = { postMessage(reply) {
    if (pendingReply && reply.message === pendingReply.message + "-completed")
        pendingReply.result = reply.data === undefined ? reply : reply.data;
}};

function dispatch(message, fields = {}) {
    const reply = {message, result: undefined};
    pendingReply = reply;
    window._messageListener({
        data: { message, id: 1, ...fields },
        origin: "emulator",
        source: window.parent
    });
    __drainTimeouts();
    pendingReply = null;
    const result = reply.result;
    if (result?.success === false)
        throw Error(message + " failed" + (result.parsedLineCount ? " at line " + result.parsedLineCount : "") + ": " + (result.exception?.message ?? result.exception ?? "parser rejected request"));
    return result;
}

function setCode(code) {
    session.code = code;
    if (code) dispatch("set-report-code", {reportCode: code});
}

function timestamp(line) {
    const first = line.indexOf("|");
    if (first < 0) return NaN;
    const end = line.indexOf("|", first + 1);
    if (end < 0) return NaN;
    let value = line.slice(first + 1, end);
    if (/^\d{4}-\d\d-\d\dT[\d:.]+$/.test(value)) value += "Z";
    return Date.parse(value);
}

function begin(arg) {
    session.region = arg.region;
    session.live = arg.live;
    session.history = arg.live;
    session.includeHistory = arg.history;
    session.scanning = !arg.live || !arg.history;
    if (arg.selected) {
        session.selected = [arg.selected];
        session.scanning = false;
    }
    setCode(arg.code || undefined);
    if (arg.live && !arg.history) {
        let anchor;
        for (const line of arg.tail.split("\n").reverse()) {
            const time = timestamp(line);
            if (Number.isFinite(time)) { anchor = time; break; }
        }
        dispatch("set-live-logging-start-time", {startTime: anchor ?? Date.now()});
    }
}

function feed(lines, offset) {
    if (session.date === undefined) {
        for (const line of lines) {
            const date = timestamp(line);
            if (!Number.isFinite(date)) continue;
            session.date = date;
            dispatch("set-start-date", {startDate: date});
            if (session.live && session.includeHistory)
                dispatch("set-live-logging-start-time", {startTime: date});
            break;
        }
    }
    if (session.live && !session.history && !session.pending) {
        for (let i = 0; i < lines.length; i++) {
            const line = lines[i];
            if (line.startsWith("01|")) {
                const fields = line.split("|");
                const zone = fields.length > 3 ? fields[3] : "";
                if (zone && session.dutyZones.has(zone)) {
                    const prefix = lines.slice(0, i);
                    if (prefix.length) dispatch("parse-lines", {lines: prefix, scanning: false,
                        selectedRegion: session.region, raidsToUpload: [], logFilePosition: offset});
                    session.pending = {lines: lines.slice(i), offset};
                    session.split = true;
                    return;
                }
                session.currentZone = zone;
            } else if (line.startsWith("33|") && session.currentZone) {
                session.dutyZones.add(session.currentZone);
            }
        }
    }
    dispatch("parse-lines", {lines, scanning: session.scanning,
        selectedRegion: session.region, raidsToUpload: session.selected, logFilePosition: offset});
    if (!session.live && session.selected.length === 0) {
        for (const line of lines) {
            const time = timestamp(line);
            if (!Number.isFinite(time)) continue;
            if (session.partyWait && time >= session.partyWait.time + 30000) resolveParty();
            if (line.startsWith("01|")) {
                const fields = line.split("|");
                if (fields.length > 3) {
                    resolveParty();
                    const entry = {time, zone: fields[3], party: null};
                    session.zones.push(entry);
                    if (fields[3] !== session.lastZone) session.awaitParty = entry;
                    session.lastZone = fields[3];
                }
            } else if (line.startsWith("03|")) {
                const fields = line.split("|");
                if (fields.length > 4) session.jobs.set(fields[2], fields[4]);
            } else if (line.startsWith("11|") && session.awaitParty) {
                const fields = line.split("|");
                const count = parseInt(fields[2], 10);
                if (count > 0) {
                    session.partyWait = {entry: session.awaitParty, ids: fields.slice(3, 3 + count), time};
                    session.awaitParty = null;
                }
            } else if (line.startsWith("260|")) {
                const fields = line.split("|");
                if (fields.length <= 3) continue;
                const active = fields[3] === "1";
                if (active && !session.combat) session.pulls.push(time);
                session.combat = active;
            }
        }
    }
    if (session.live && !session.history) {
        for (const line of lines) {
            if (!line.startsWith("33|")) continue;
            if (session.wipes && line.includes("|40000011|")) dispatch("call-wipe");
            if (/\|400000(?:11|02|03|05)\|/.test(line)) session.director = true;
        }
    }
}

// Party signature (member ids + jobs) taken shortly after entering a zone, so consecutive
// runs by the identical group can be merged and a changed player or job kept separate.
function resolveParty() {
    const wait = session.partyWait;
    if (!wait) return;
    session.partyWait = null;
    wait.entry.party = wait.ids.slice().sort().map(id => id + ":" + (session.jobs.get(id) ?? "?")).join(",");
}

function raids() {
    session.raids = dispatch("collect-scanned-raids") ?? [];
    return session.raids.length;
}

function raidDetails() {
    resolveParty();
    raids();
    return {raids: session.raids, zones: session.zones, pulls: session.pulls};
}

function restart() {
    dispatch("clear-state");
    session.code = undefined;
    if (session.date !== undefined) dispatch("set-start-date", {startDate: session.date});
    session.current = session.master = null;
    session.parts = [];
    session.currentZone = "";
    session.dutyZones.clear();
    session.split = false;
    const pending = session.pending;
    session.pending = null;
    if (pending) {
        const first = pending.lines[0]?.split("|");
        if (first?.[0] === "01" && first.length > 3) session.currentZone = first[3];
        dispatch("parse-lines", {lines: pending.lines, scanning: false,
            selectedRegion: session.region, raidsToUpload: [], logFilePosition: pending.offset});
    }
}

function replay(index) {
    dispatch("clear-state");
    setCode(session.code);
    if (session.date !== undefined) dispatch("set-start-date", {startDate: session.date});
    session.selected = [session.raids[index]];
    session.scanning = false;
}

function collect(arg) {
    session.current = arg.provisional ? dispatch("collect-in-progress-fight") :
        dispatch("collect-fights", {pushFightIfNeeded: arg.final, scanningOnly: false});
    session.master = null;
    return session.current?.fights?.length ?? 0;
}

function prepare(index) {
    const data = session.current, fight = data.fights[index];
    const events = fight.eventsString || "";
    let end = events.length;
    while (end && (events[end-1] === "\n" || events[end-1] === "\r")) end--;
    const start = events.lastIndexOf("\n", end-1) + 1;
    const pipe = events.indexOf("|", start);
    const second = events.indexOf("\n", events.indexOf("\n") + 1);
    if (!end || second < 0 || start <= second || pipe < start || pipe >= end) return null;
    const timestamp = events.slice(start, pipe);
    if (!/^-?\d+$/.test(timestamp)) return null;
    const count = fight.eventCount ?? 0;
    if (!session.master) session.master = dispatch("collect-master-info", {reportCode: session.code});
    const m = session.master;
    if (typeof m?.actorsString !== "string") throw Error("Missing master table");
    const version = (data.logVersion ?? 72) + "|" + (data.gameVersion ?? 1);
    const master = [version + "|" + (data.logFileDetails ?? "") + "\n"];
    for (const [id, field] of [["Actor","actors"],["Ability","abilities"],["Tuple","tuples"],["Pet","pets"]]) {
        const part = m[field + "String"] || "";
        master.push((m["lastAssigned" + id + "ID"] ?? 0) + "\n", part);
        if (part && !part.endsWith("\n")) master.push("\n");
    }
    session.parts = [master, [version + "\n" + count + "\n", events], [m.playersString || ""]];
    return {start: data.startTime ?? 0, end: (data.startTime ?? 0) + Number(timestamp), count};
}

function piece(group, part, offset) {
    const value = session.parts[group][part];
    if (value === undefined) return null;
    let end = Math.min(offset + 32768, value.length);
    if (end < value.length && /[\uD800-\uDBFF]/.test(value[end-1])) end--;
    return value.slice(offset, end);
}

function control(op, arg) {
    switch (op) {
        case "begin": begin(arg); break;
        case "code": setCode(arg); break;
        case "raids": return raids();
        case "raid-details": return raidDetails();
        case "split": return session.split;
        case "restart": restart(); break;
        case "replay": replay(arg); break;
        case "tail": session.history = false; session.scanning = false; session.wipes = arg; break;
        case "director": { const seen = session.director; session.director = false; return seen; }
        case "inactive": return !!dispatch("check-dungeon-inactivity", {clientSideTime: Date.now()})?.justFired;
        case "collect": return collect(arg);
        case "count": return session.current?.fights?.[0]?.eventCount ?? 0;
        case "prepare": return prepare(arg);
        case "zip64": return session.parts[arg].reduce((sum, part) => sum + part.length * 3, 0) >= 0xffffffff;
        case "release": session.current = session.master = null; session.parts = []; break;
        default: throw Error("Unknown parser command");
    }
    return null;
}
