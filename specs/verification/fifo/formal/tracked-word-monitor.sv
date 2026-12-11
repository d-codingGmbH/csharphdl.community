// Read-only monitor for the emitted FIFO with an arbitrary tracked accepted word.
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

(* keep *) wire [@@ADDRESS_MSB@@:0] m22_actual_head = @@HEAD@@;
(* keep *) wire [@@ADDRESS_MSB@@:0] m22_actual_tail = @@TAIL@@;
(* keep *) wire [@@ADDRESS_MSB@@:0] m22_actual_next_head = @@NEXT_HEAD@@;
(* keep *) wire [@@ADDRESS_MSB@@:0] m22_actual_next_tail = @@NEXT_TAIL@@;

wire m22_clear = m22_actual_reset || m22_actual_flush || m22_actual_abort;
wire m22_push = m22_actual_input_valid && m22_actual_input_ready;
wire m22_pop = m22_actual_output_valid && m22_actual_output_ready;

// Reference acceptance uses the interface and independent occupancy, never DUT ready/valid.
reg [@@COUNT_MSB@@:0] m22_reference_count = 0;
reg [@@ADDRESS_MSB@@:0] m22_reference_head = 0;
reg [@@ADDRESS_MSB@@:0] m22_reference_tail = 0;
wire m22_reference_valid = !m22_clear && m22_reference_count != 0;
wire m22_reference_pop = m22_reference_valid && m22_actual_output_ready;
wire m22_reference_ready = !m22_clear && (m22_reference_count < @@DEPTH@@ || m22_reference_pop);
wire m22_reference_push = m22_actual_input_valid && m22_reference_ready;
wire [@@EXTENDED_MSB@@:0] m22_reference_next_count =
    m22_clear ? 0 : {1'b0, m22_reference_count} + m22_reference_push - m22_reference_pop;
wire m22_wrap_head = m22_reference_pop && m22_reference_head == @@DEPTH@@ - 1;
wire m22_wrap_tail = m22_reference_push && m22_reference_tail == @@DEPTH@@ - 1;
wire [@@ADDRESS_MSB@@:0] m22_reference_next_head =
    m22_clear || m22_wrap_head ? 0 : m22_reference_head + m22_reference_pop;
wire [@@ADDRESS_MSB@@:0] m22_reference_next_tail =
    m22_clear || m22_wrap_tail ? 0 : m22_reference_tail + m22_reference_push;

// The solver may select any accepted offer. For every choice, rank is the number
// of older words still queued. A simultaneous pop removes one older word
// before capture. Clear discards the obligation.
(* anyseq *) reg m22_choose;
(* keep *) reg m22_tracked = 0;
(* keep *) reg [@@COUNT_MSB@@:0] m22_rank = 0;
(* keep *) reg [@@DATA_MSB@@:0] m22_word;
wire m22_capture = !m22_tracked && m22_reference_push && m22_choose;
wire m22_tracked_pop = m22_tracked && m22_rank == 0 && m22_reference_pop;
wire m22_next_tracked = !m22_clear && (m22_capture || (m22_tracked && !m22_tracked_pop));
wire [@@COUNT_MSB@@:0] m22_next_rank =
    m22_capture ? m22_reference_count - m22_reference_pop : m22_rank - m22_reference_pop;
wire [@@DATA_MSB@@:0] m22_next_word = m22_capture ? m22_actual_input_data : m22_word;

always @(posedge m22_actual_clock) begin
    m22_reference_count <= m22_reference_next_count[@@COUNT_MSB@@:0];
    m22_reference_head <= m22_reference_next_head;
    m22_reference_tail <= m22_reference_next_tail;
    m22_tracked <= m22_next_tracked;
    if (m22_next_tracked) m22_rank <= m22_next_rank;
    if (m22_capture) m22_word <= m22_actual_input_data;
end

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
    m22_actual_next_count <= @@DEPTH@@ && {1'b0, m22_actual_next_count} == m22_reference_next_count &&
    m22_actual_head == m22_reference_head && m22_actual_tail == m22_reference_tail &&
    m22_actual_next_head == m22_reference_next_head && m22_actual_next_tail == m22_reference_next_tail;
(* keep *) wire m22_p_count_step = {1'b0, m22_actual_next_count} == m22_integer_next_count;
(* keep *) wire m22_p_no_underflow = m22_reference_count != 0 || !m22_pop;
(* keep *) wire m22_p_no_overflow = m22_reference_count != @@DEPTH@@ || m22_pop || !m22_push;
(* keep *) wire m22_p_handshake = m22_actual_input_ready == m22_reference_ready &&
    m22_actual_output_valid == m22_reference_valid &&
    m22_actual_next_input_ready == m22_post_ready && m22_actual_next_output_valid == m22_post_valid;
(* keep *) wire m22_p_clear = !m22_clear || (!m22_push && !m22_pop && m22_actual_next_count == 0);
(* keep *) wire m22_p_data_order =
    (!(m22_reference_valid && m22_tracked && m22_rank == 0) || m22_actual_output_data == m22_word) &&
    (!(m22_post_valid && m22_next_tracked && m22_next_rank == 0) || m22_actual_next_output_data == m22_next_word);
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

reg m22_deep_capture = 0;
reg m22_deep_pop_seen = 0;
reg m22_full_exchange_seen = 0;
reg m22_head_wrap_seen = 0;
reg m22_tail_wrap_seen = 0;
always @(posedge m22_actual_clock) begin
    if (m22_clear) begin
        m22_deep_capture <= 0;
        m22_deep_pop_seen <= 0;
        m22_full_exchange_seen <= 0;
        m22_head_wrap_seen <= 0;
        m22_tail_wrap_seen <= 0;
    end else begin
        if (m22_capture) m22_deep_capture <= m22_next_rank >= 64;
        if (m22_tracked_pop && m22_deep_capture) m22_deep_pop_seen <= 1;
        if (m22_cover_full_exchange) m22_full_exchange_seen <= 1;
        if (m22_wrap_head) m22_head_wrap_seen <= 1;
        if (m22_wrap_tail) m22_tail_wrap_seen <= 1;
    end
end
(* keep *) wire m22_cover_episode = m22_deep_pop_seen && m22_full_exchange_seen &&
    m22_head_wrap_seen && m22_tail_wrap_seen && m22_actual_flush && m22_reference_count != 0;

`ifdef CHDL_FIFO_COVER
always @* cover(`CHDL_FIFO_COVER);
`endif
