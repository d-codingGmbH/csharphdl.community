// the associated contract read-only monitor appended inside the actual emitted DUT module.
// Tokens bind actual canonical storage/proposals and a source-derived, renamed
// combinational DAG evaluated with those proposals and unchanged current inputs.
// SAT step s is PRE logical edge s-1. next_* is a same-offer POST expression
// projection, not the subsequent PRE sample and not a native phase label.
(* keep *) wire m22_actual_clock = @@CLOCK@@;
(* keep *) wire m22_actual_reset = @@RESET@@;
(* keep *) wire m22_actual_flush = @@FLUSH@@;
(* keep *) wire m22_actual_abort = @@ABORT@@;
(* keep *) wire m22_actual_input_valid = @@INPUT_VALID@@;
(* keep *) wire [7:0] m22_actual_input_data = @@INPUT_DATA@@;
(* keep *) wire m22_actual_output_ready = @@OUTPUT_READY@@;
(* keep *) wire m22_actual_input_ready = @@INPUT_READY@@;
(* keep *) wire m22_actual_output_valid = @@OUTPUT_VALID@@;
(* keep *) wire [7:0] m22_actual_output_data = @@OUTPUT_DATA@@;
(* keep *) wire [1:0] m22_actual_count = @@COUNT@@;
(* keep *) wire m22_actual_head = @@HEAD@@;
(* keep *) wire m22_actual_tail = @@TAIL@@;
(* keep *) wire [7:0] m22_actual_read_q = @@READ_Q@@;
(* keep *) wire [7:0] m22_actual_slot0 = @@RAM@@[0];
(* keep *) wire [7:0] m22_actual_slot1 = @@RAM@@[1];
(* keep *) wire [1:0] m22_actual_next_count = @@NEXT_COUNT@@;
(* keep *) wire m22_actual_next_head = @@NEXT_HEAD@@;
(* keep *) wire m22_actual_next_tail = @@NEXT_TAIL@@;
(* keep *) wire [7:0] m22_actual_next_read_q = @@NEXT_READ_Q@@;
(* keep *) wire m22_actual_next_input_ready = @@NEXT_INPUT_READY@@;
(* keep *) wire m22_actual_next_output_valid = @@NEXT_OUTPUT_VALID@@;
(* keep *) wire [7:0] m22_actual_next_output_data = @@NEXT_OUTPUT_DATA@@;

wire m22_clear = m22_actual_reset || m22_actual_flush || m22_actual_abort;
wire m22_actual_push = m22_actual_input_valid && m22_actual_input_ready;
wire m22_actual_pop = m22_actual_output_valid && m22_actual_output_ready;

// Independent shift queue. Its transitions never follow actual DUT Ready.
reg [1:0] m22_reference_count = 0;
reg [7:0] m22_reference_first, m22_reference_second;
wire m22_reference_valid = !m22_clear && m22_reference_count != 0;
wire m22_reference_pop = m22_reference_valid && m22_actual_output_ready;
wire m22_reference_ready = !m22_clear && (m22_reference_count < 2 || m22_reference_pop);
wire m22_reference_push = m22_actual_input_valid && m22_reference_ready;
wire [2:0] m22_reference_next_count = m22_clear ? 3'd0 :
    {1'b0, m22_reference_count} + m22_reference_push - m22_reference_pop;
wire [7:0] m22_reference_next_first = m22_clear ? m22_reference_first :
    m22_reference_push && (m22_reference_count == 0 ||
        (m22_reference_count == 1 && m22_reference_pop)) ? m22_actual_input_data :
    m22_reference_pop ? m22_reference_second : m22_reference_first;
always @(posedge m22_actual_clock) begin
    m22_reference_count <= m22_reference_next_count[1:0];
    if (!m22_clear) begin
        if (m22_reference_pop) m22_reference_first <= m22_reference_second;
        if (m22_reference_push) begin
            if (m22_reference_count == 0 || (m22_reference_count == 1 && m22_reference_pop))
                m22_reference_first <= m22_actual_input_data;
            else m22_reference_second <= m22_actual_input_data;
        end
    end
end

// Binary clock/payload/control abstraction is fixed by SAT/input types.
// Only initial reset and weak actual-ready producer hold are assumed here.
reg m22_started = 0, m22_pending = 0;
reg [7:0] m22_held_offer;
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

wire m22_post_reference_valid = !m22_clear && m22_reference_next_count != 0;
wire m22_post_reference_ready = !m22_clear &&
    (m22_reference_next_count < 2 || (m22_post_reference_valid && m22_actual_output_ready));
wire [3:0] m22_integer_next_count = m22_clear ? 4'd0 :
    {2'b0, m22_actual_count} + m22_actual_push - m22_actual_pop;
wire m22_p_capacity = m22_actual_count <= 2 && m22_actual_count == m22_reference_count &&
    m22_actual_next_count <= 2 && {1'b0, m22_actual_next_count} == m22_reference_next_count;
wire m22_p_count_step = {2'b0, m22_actual_next_count} == m22_integer_next_count;
wire m22_p_no_underflow = m22_reference_count != 0 || !m22_actual_pop;
wire m22_p_no_overflow = m22_reference_count != 2 || m22_actual_pop || !m22_actual_push;
wire m22_p_handshake = m22_actual_input_ready == m22_reference_ready &&
    m22_actual_output_valid == m22_reference_valid &&
    m22_actual_push == m22_reference_push && m22_actual_pop == m22_reference_pop &&
    m22_actual_next_input_ready == m22_post_reference_ready &&
    m22_actual_next_output_valid == m22_post_reference_valid;
wire m22_p_clear = !m22_clear ||
    (!m22_actual_push && !m22_actual_pop && m22_actual_next_count == 0);
wire m22_p_data_order = (!m22_reference_valid || m22_actual_output_data == m22_reference_first) &&
    (!m22_post_reference_valid || m22_actual_next_output_data == m22_reference_next_first);
wire m22_p_stalled_output = !(m22_actual_output_valid && !m22_actual_output_ready && !m22_clear) ||
    (m22_actual_next_output_valid && m22_actual_next_output_data == m22_actual_output_data);

// Representation is a proved auxiliary assertion, never an assumed premise.
// Head cache adds no capacity. Invalid queue bytes/cache remain unconstrained.
wire [7:0] m22_head_byte = m22_actual_head ? m22_actual_slot1 : m22_actual_slot0;
wire [7:0] m22_other_byte = m22_actual_head ? m22_actual_slot0 : m22_actual_slot1;
wire m22_representation = m22_actual_count == m22_reference_count && m22_reference_count <= 2 &&
    (m22_actual_count == 1 ? m22_actual_head != m22_actual_tail : m22_actual_head == m22_actual_tail) &&
    (m22_reference_count == 0 || (m22_head_byte == m22_reference_first &&
        m22_actual_read_q == m22_reference_first)) &&
    (m22_reference_count != 2 || m22_other_byte == m22_reference_second);
(* keep *) wire m22_all_safety = m22_p_capacity && m22_p_count_step && m22_p_no_underflow &&
    m22_p_no_overflow && m22_p_handshake && m22_p_clear && m22_p_data_order &&
    m22_p_stalled_output && m22_representation;
always @* begin
    assert(m22_p_capacity);       // m22.prop.capacity
    assert(m22_p_count_step);     // m22.prop.count-step
    assert(m22_p_no_underflow);   // m22.prop.no-underflow
    assert(m22_p_no_overflow);    // m22.prop.no-overflow
    assert(m22_p_handshake);      // m22.prop.handshake
    assert(m22_p_clear);          // m22.prop.clear
    assert(m22_p_data_order);     // m22.prop.data-order
    assert(m22_p_stalled_output); // m22.prop.stalled-output
    assert(m22_representation);   // auxiliary proved invariant
end
