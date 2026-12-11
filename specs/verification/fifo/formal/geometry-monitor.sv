// Read-only monitor inserted into the verified emitted FIFO module.
(* keep *) wire m22_actual_clock = @@CLOCK@@;
(* keep *) wire m22_actual_reset = @@RESET@@;
(* keep *) wire m22_actual_flush = @@FLUSH@@;
(* keep *) wire m22_actual_abort = @@ABORT@@;
(* keep *) wire m22_actual_input_valid = @@INPUT_VALID@@;
(* keep *) wire [@@DATA_MSB@@:0] m22_actual_input_data = @@INPUT_DATA@@;
(* keep *) wire m22_actual_output_ready = @@OUTPUT_READY@@;
(* keep *) wire m22_actual_input_ready = @@INPUT_READY@@;
(* keep *) wire m22_actual_output_valid = @@OUTPUT_VALID@@;
(* keep *) wire [@@DATA_MSB@@:0] m22_actual_output_data = @@OUTPUT_DATA@@;
(* keep *) wire [@@COUNT_MSB@@:0] m22_actual_count = @@COUNT@@;
(* keep *) wire [@@COUNT_MSB@@:0] m22_actual_next_count = @@NEXT_COUNT@@;
(* keep *) wire m22_actual_next_input_ready = @@NEXT_INPUT_READY@@;
(* keep *) wire m22_actual_next_output_valid = @@NEXT_OUTPUT_VALID@@;
(* keep *) wire [@@DATA_MSB@@:0] m22_actual_next_output_data = @@NEXT_OUTPUT_DATA@@;

wire m22_clear = m22_actual_reset || m22_actual_flush || m22_actual_abort;
wire m22_push = m22_actual_input_valid && m22_actual_input_ready;
wire m22_pop = m22_actual_output_valid && m22_actual_output_ready;

// An independent shift queue, with acceptance driven by reference occupancy.
reg [@@COUNT_MSB@@:0] m22_reference_count = 0;
reg [@@DATA_MSB@@:0] m22_reference_words [0:@@DEPTH@@-1];
wire m22_reference_valid = !m22_clear && m22_reference_count != 0;
wire m22_reference_pop = m22_reference_valid && m22_actual_output_ready;
wire m22_reference_ready = !m22_clear && (m22_reference_count < @@DEPTH@@ || m22_reference_pop);
wire m22_reference_push = m22_actual_input_valid && m22_reference_ready;
wire [@@COUNT_MSB@@:0] m22_append = m22_reference_count - m22_reference_pop;
wire [@@EXTENDED_MSB@@:0] m22_reference_next_count =
    m22_clear ? 0 : {1'b0, m22_reference_count} + m22_reference_push - m22_reference_pop;
wire [@@DATA_MSB@@:0] m22_reference_front = m22_reference_words[0];
wire [@@DATA_MSB@@:0] m22_reference_next_front =
    m22_reference_push && m22_append == 0 ? m22_actual_input_data :
    m22_reference_pop ? m22_reference_words[1] : m22_reference_front;
always @(posedge m22_actual_clock)
    m22_reference_count <= m22_reference_next_count[@@COUNT_MSB@@:0];
genvar m22_idx;
generate
    for (m22_idx = 0; m22_idx < @@DEPTH@@; m22_idx = m22_idx + 1) begin: m22_queue_slot
        if (m22_idx < @@DEPTH@@ - 1) begin: m22_shiftable
            always @(posedge m22_actual_clock)
                if (!m22_clear) begin
                    if (m22_reference_push && m22_append == m22_idx)
                        m22_reference_words[m22_idx] <= m22_actual_input_data;
                    else if (m22_reference_pop)
                        m22_reference_words[m22_idx] <= m22_reference_words[m22_idx + 1];
                end
        end else begin: m22_last
            always @(posedge m22_actual_clock)
                if (!m22_clear && m22_reference_push && m22_append == m22_idx)
                    m22_reference_words[m22_idx] <= m22_actual_input_data;
        end
    end
endgenerate

// Yosys selects a binary input/state abstraction and one abstract rising edge per step.
(* keep *) reg m22_started = 0;
reg m22_pending = 0;
reg [@@DATA_MSB@@:0] m22_held_offer;
always @* begin
    assume(m22_started || m22_actual_reset);
    assume(!m22_pending || m22_clear ||
        (m22_actual_input_valid && m22_actual_input_data == m22_held_offer));
end
always @(posedge m22_actual_clock) begin
    m22_started <= 1;
    m22_pending <= !m22_clear && m22_actual_input_valid && !m22_actual_input_ready;
    if (!m22_clear && m22_actual_input_valid && !m22_actual_input_ready)
        m22_held_offer <= m22_actual_input_data;
end

wire m22_post_valid = !m22_clear && m22_reference_next_count != 0;
wire m22_post_ready = !m22_clear &&
    (m22_reference_next_count < @@DEPTH@@ || (m22_post_valid && m22_actual_output_ready));
wire [@@EXTENDED_MSB@@:0] m22_integer_next_count = m22_clear ? 0 :
    {1'b0, m22_actual_count} + m22_push - m22_pop;
(* keep *) wire m22_p_capacity = m22_actual_count <= @@DEPTH@@ && m22_actual_count == m22_reference_count &&
    m22_actual_next_count <= @@DEPTH@@ && {1'b0, m22_actual_next_count} == m22_reference_next_count;
(* keep *) wire m22_p_count_step = {1'b0, m22_actual_next_count} == m22_integer_next_count;
(* keep *) wire m22_p_no_underflow = m22_reference_count != 0 || !m22_pop;
(* keep *) wire m22_p_no_overflow = m22_reference_count != @@DEPTH@@ || m22_pop || !m22_push;
(* keep *) wire m22_p_handshake = m22_actual_input_ready == m22_reference_ready &&
    m22_actual_output_valid == m22_reference_valid &&
    m22_actual_next_input_ready == m22_post_ready && m22_actual_next_output_valid == m22_post_valid;
(* keep *) wire m22_p_clear = !m22_clear || (!m22_push && !m22_pop && m22_actual_next_count == 0);
(* keep *) wire m22_p_data_order =
    (!m22_reference_valid || m22_actual_output_data == m22_reference_front) &&
    (!m22_post_valid || m22_actual_next_output_data == m22_reference_next_front);
(* keep *) wire m22_p_stalled_output = !(m22_actual_output_valid && !m22_actual_output_ready && !m22_clear) ||
    (m22_actual_next_output_valid && m22_actual_next_output_data == m22_actual_output_data);

always @* begin
    assert(m22_p_capacity);
    assert(m22_p_count_step);
    assert(m22_p_no_underflow);
    assert(m22_p_no_overflow);
    assert(m22_p_handshake);
    assert(m22_p_clear);
    assert(m22_p_data_order);
    assert(m22_p_stalled_output);
end

(* keep *) wire m22_cover_active = m22_started && !m22_clear;
(* keep *) wire m22_cover_push = m22_cover_active && m22_push;
(* keep *) wire m22_cover_pop = m22_cover_active && m22_pop;
(* keep *) wire m22_cover_full = m22_cover_active && m22_actual_count == @@DEPTH@@;
(* keep *) wire m22_cover_drain = m22_cover_active && m22_pop && !m22_push && m22_actual_count == 1;
(* keep *) wire m22_cover_full_exchange = m22_cover_full && m22_push && m22_pop;
(* keep *) wire m22_cover_stalled_input = m22_cover_active && m22_actual_input_valid && !m22_actual_input_ready;
(* keep *) wire m22_cover_stalled_output = m22_cover_active && m22_actual_output_valid && !m22_actual_output_ready;
