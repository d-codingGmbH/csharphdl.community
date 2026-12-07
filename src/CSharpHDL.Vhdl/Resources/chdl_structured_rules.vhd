-- m15-vhdl-native-rules-v1: additive exact products and unsigned-count shifts.
library ieee;
use ieee.std_logic_1164.all;
use ieee.numeric_std.all;
use work.chdl_rules.all;
package chdl_m15_rules is
  function chdl_m15_multiply_full(a,b: std_ulogic_vector; signed_view: boolean) return std_ulogic_vector;
  function chdl_m15_multiply_narrow(a,b: std_ulogic_vector; width: positive; signed_view: boolean) return std_ulogic_vector;
  function chdl_m15_shift_left(a,count: std_ulogic_vector) return std_ulogic_vector;
  function chdl_m15_logical_shift_right(a,count: std_ulogic_vector) return std_ulogic_vector;
  function chdl_m15_arithmetic_shift_right(a,count: std_ulogic_vector) return std_ulogic_vector;
end package;
library ieee;
use ieee.std_logic_1164.all;
use ieee.numeric_std.all;
use work.chdl_rules.all;
package body chdl_m15_rules is
  function chdl_m15_binary(a: std_ulogic_vector) return boolean is
  begin
    for i in a'range loop
      if a(i)/='0' and a(i)/='1' then return false; end if;
    end loop;
    return true;
  end function;
  function chdl_m15_distance(count: std_ulogic_vector; bound: positive) return natural is
    alias cc: std_ulogic_vector(count'length-1 downto 0) is count;
    variable magnitude: natural:=0;
  begin
    assert bound<=4096 report "M15_TYPE|shift_bound" severity failure;
    -- Called only after the complete count has passed the binary-state check.
    -- Until saturation magnitude<bound, so this never converts a wide count
    -- to an overflowing host integer, even when the count has 129+ bits.
    for i in cc'range loop
      magnitude:=magnitude*2;
      if cc(i)='1' then magnitude:=magnitude+1; end if;
      if magnitude>=bound then return bound; end if;
    end loop;
    return magnitude;
  end function;
  function chdl_m15_multiply_full(a,b: std_ulogic_vector; signed_view: boolean) return std_ulogic_vector is
    variable aa: std_ulogic_vector(a'length-1 downto 0):=chdl_guard(a);
    variable bb: std_ulogic_vector(b'length-1 downto 0):=chdl_guard(b);
    variable full: std_ulogic_vector(a'length+b'length-1 downto 0):=(others=>'X');
  begin
    assert full'length<=4096 report "M15_TYPE|multiply_full_width" severity failure;
    if not chdl_m15_binary(aa) or not chdl_m15_binary(bb) then return full; end if;
    -- numeric_std multiplication returns exactly a'length+b'length bits.
    -- Both operands use their genuine common signed or unsigned numeric view.
    if signed_view then full:=std_ulogic_vector(signed(aa)*signed(bb));
    else full:=std_ulogic_vector(unsigned(aa)*unsigned(bb)); end if;
    return chdl_guard(full);
  end function;
  function chdl_m15_multiply_narrow(a,b: std_ulogic_vector; width: positive; signed_view: boolean) return std_ulogic_vector is
    variable full: std_ulogic_vector(a'length+b'length-1 downto 0):=chdl_m15_multiply_full(a,b,signed_view);
  begin
    assert width<full'length report "M15_TYPE|multiply_narrow_width" severity failure;
    return chdl_guard(full(width-1 downto 0));
  end function;
  function chdl_m15_shift_left(a,count: std_ulogic_vector) return std_ulogic_vector is
    variable aa: std_ulogic_vector(a'length-1 downto 0):=chdl_guard(a);
    variable cc: std_ulogic_vector(count'length-1 downto 0):=chdl_guard(count);
    variable result_value: std_ulogic_vector(a'length-1 downto 0):=(others=>'0');
    variable distance: natural;
  begin
    if not chdl_m15_binary(cc) then result_value:=(others=>'X'); return result_value; end if;
    distance:=chdl_m15_distance(cc,aa'length);
    if distance>=aa'length then return result_value; end if;
    for i in 0 to aa'length-1 loop
      if i>=distance then result_value(i):=aa(i-distance); end if;
    end loop;
    return result_value;
  end function;
  function chdl_m15_logical_shift_right(a,count: std_ulogic_vector) return std_ulogic_vector is
    variable aa: std_ulogic_vector(a'length-1 downto 0):=chdl_guard(a);
    variable cc: std_ulogic_vector(count'length-1 downto 0):=chdl_guard(count);
    variable result_value: std_ulogic_vector(a'length-1 downto 0):=(others=>'0');
    variable distance: natural;
  begin
    if not chdl_m15_binary(cc) then result_value:=(others=>'X'); return result_value; end if;
    distance:=chdl_m15_distance(cc,aa'length);
    if distance>=aa'length then return result_value; end if;
    for i in 0 to aa'length-1 loop
      if i+distance<aa'length then result_value(i):=aa(i+distance); end if;
    end loop;
    return result_value;
  end function;
  function chdl_m15_arithmetic_shift_right(a,count: std_ulogic_vector) return std_ulogic_vector is
    variable aa: std_ulogic_vector(a'length-1 downto 0):=chdl_guard(a);
    variable cc: std_ulogic_vector(count'length-1 downto 0):=chdl_guard(count);
    variable result_value: std_ulogic_vector(a'length-1 downto 0):=(others=>aa(aa'high));
    variable distance: natural;
  begin
    if not chdl_m15_binary(cc) then result_value:=(others=>'X'); return result_value; end if;
    distance:=chdl_m15_distance(cc,aa'length);
    if distance>=aa'length then return result_value; end if;
    for i in 0 to aa'length-1 loop
      if i+distance<aa'length then result_value(i):=aa(i+distance); end if;
    end loop;
    return result_value;
  end function;
end package body;
