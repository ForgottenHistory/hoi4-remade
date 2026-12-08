#!/bin/sh
# Stop Play, recompile, start Play and wait for the bridge (the editor settings for running unfocused stay on).
U="--caller plugin --skill unity-cli"
unity command editor.playmode stop $U >/dev/null 2>&1
unity command script recompile $U >/dev/null 2>&1
for i in $(seq 1 60); do s=$(unity command script recompile_status $U 2>&1); echo "$s" | grep -q "status: completed" && break; sleep 5; done
echo "$s" | grep -i "compilationFailed"
unity command editor set_auto_tick $U >/dev/null 2>&1
unity command editor.playmode set_run_in_background $U >/dev/null 2>&1
unity command editor.playmode start $U >/dev/null 2>&1
for i in $(seq 1 90); do python Assets/Archon-Engine/Tools~/bridge/bridge.py time 2>&1 | grep -q 1936 && break; sleep 5; done
sleep 5
