# Local qualification fixture for tool/report discovery.
# Run in a new work directory with the two pinned inputs.
set part xc7a100tcsg324-1
if {[llength [get_parts $part]] != 1} {
    error "CHDL_PART_UNAVAILABLE $part"
}
foreach file {counter.v counter.xdc} {
    if {![file isfile $file]} { error "CHDL_MISSING_INPUT $file" }
}
if {[file exists reports]} { error "CHDL_OUTPUT_EXISTS reports" }
file mkdir reports
set_param general.maxThreads 2
read_verilog counter.v
read_xdc counter.xdc
synth_design -top timing_fixture -part $part
report_utilization -file reports/mapped-utilization.rpt
write_checkpoint reports/mapped.dcp
opt_design
place_design
route_design
write_checkpoint reports/routed.dcp
report_route_status -file reports/route-status.rpt
report_utilization -file reports/routed-utilization.rpt
report_timing_summary -delay_type min_max -report_unconstrained -check_timing_verbose -file reports/timing-summary.rpt
check_timing -verbose -file reports/timing-coverage.rpt
report_exceptions -file reports/exceptions.rpt
foreach {kind delay} {setup max hold min} {
    set paths [get_timing_paths -delay_type $delay -no_report_unconstrained -max_paths 1]
    if {[llength $paths] != 1} { error "CHDL_TIMING_PATH_MISSING $kind" }
    set slack [get_property SLACK $paths]
    if {![string is double -strict $slack] || ![expr {abs($slack) < Inf}]} {
        error "CHDL_TIMING_SLACK_INVALID $kind"
    }
    puts "CHDL_ROUTED_SLACK_NS $kind $slack"
}
puts "CHDL_CALIBRATION_REPORTS_WRITTEN"
