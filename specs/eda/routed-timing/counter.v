// routed timing independently owned native timing fixture. Never programmed.
module timing_fixture(input wire clk, output wire led);
    reg [7:0] phase = 8'd0;
    always @(posedge clk) phase <= phase + 8'd1;
    assign led = phase[7];
endmodule
