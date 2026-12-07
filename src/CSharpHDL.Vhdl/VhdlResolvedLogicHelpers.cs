using System.Text;

namespace CSharpHDL.Vhdl;

/// <summary>Separate M31 simulation helpers. Invalid transient proposals are
/// checked by source-bound postponed guards, never accepted as observations.</summary>
public static class VhdlResolvedLogicHelpers
{
    public const string Version = "m31-vhdl-fixed-slots-v1";
    public static GeneratedVhdlFile File { get; } = new("rtl/chdl_m31_rules.vhd", Encoding.UTF8.GetBytes(Text));
    public const string Text = """
library ieee;
use ieee.std_logic_1164.all;
package chdl_m31_rules is
  function m31_pack(v: std_ulogic) return std_ulogic_vector;
  function m31_scalar(v: std_ulogic_vector) return std_ulogic;
  function m31_known(v: std_ulogic) return boolean;
  function m31_known(v: std_ulogic_vector) return boolean;
  function m31_four(v: std_ulogic) return boolean;
  function m31_four(v: std_ulogic_vector) return boolean;
  function m31_clean4(v: std_ulogic) return std_ulogic;
  function m31_clean4(v: std_ulogic_vector) return std_ulogic_vector;
  function m31_mux(s: std_ulogic; a,b: std_ulogic_vector) return std_ulogic_vector;
  function m31_mux(s: boolean; a,b: std_ulogic_vector) return std_ulogic_vector;
  function m31_exact(a,b: std_ulogic_vector) return std_ulogic;
  function m31_conversion_ok(v: std_ulogic_vector; target: natural; strict: boolean) return boolean;
  function m31_convert(v: std_ulogic_vector; target: natural; strict: boolean; xmap: std_ulogic) return std_ulogic_vector;
  function m31_resolve(a,b,c,d: std_ulogic_vector; count: natural) return std_ulogic_vector;
end package;
package body chdl_m31_rules is
  function m31_pack(v: std_ulogic) return std_ulogic_vector is
  begin return std_ulogic_vector'(0=>v); end function;
  function m31_scalar(v: std_ulogic_vector) return std_ulogic is
  begin return v(v'right); end function;
  function m31_known(v: std_ulogic) return boolean is
  begin return v='0' or v='1'; end function;
  function m31_known(v: std_ulogic_vector) return boolean is
  begin for i in v'range loop if not m31_known(v(i)) then return false; end if; end loop; return true; end function;
  function m31_four(v: std_ulogic) return boolean is
  begin return v='0' or v='1' or v='X' or v='Z'; end function;
  function m31_four(v: std_ulogic_vector) return boolean is
  begin for i in v'range loop if not m31_four(v(i)) then return false; end if; end loop; return true; end function;
  function m31_clean4(v: std_ulogic) return std_ulogic is
  begin return to_x01z(v); end function;
  function m31_clean4(v: std_ulogic_vector) return std_ulogic_vector is
  begin return to_x01z(v); end function;
  function m31_mux(s: std_ulogic; a,b: std_ulogic_vector) return std_ulogic_vector is
    variable r: std_ulogic_vector(a'range):=(others=>'X');
  begin if s='1' then return a; elsif s='0' then return b; else return r; end if; end function;
  function m31_mux(s: boolean; a,b: std_ulogic_vector) return std_ulogic_vector is
  begin if s then return a; else return b; end if; end function;
  function m31_exact(a,b: std_ulogic_vector) return std_ulogic is
  begin if a=b then return '1'; else return '0'; end if; end function;
  function m31_conversion_ok(v: std_ulogic_vector; target: natural; strict: boolean) return boolean is
  begin
    if not strict then return true; end if;
    for i in v'range loop
      if target=2 and not m31_known(v(i)) then return false; end if;
      if target=4 and not m31_four(v(i)) then return false; end if;
    end loop;
    return true;
  end function;
  function m31_convert(v: std_ulogic_vector; target: natural; strict: boolean; xmap: std_ulogic) return std_ulogic_vector is
    variable r: std_ulogic_vector(v'range):=(others=>'X');
  begin
    -- Placeholder results during HDL deltas carry no successful observation
    -- meaning. The exact active source call is checked after delta quiescence.
    if not m31_conversion_ok(v,target,strict) then return r; end if;
    for i in v'range loop
      if target=9 then r(i):=v(i);
      elsif target=4 then r(i):=to_x01z(v(i));
      elsif v(i)='0' or v(i)='1' then r(i):=v(i);
      elsif not strict and v(i)='L' then r(i):='0';
      elsif not strict and v(i)='H' then r(i):='1';
      else r(i):=xmap;
      end if;
    end loop;
    return r;
  end function;
  function m31_resolve(a,b,c,d: std_ulogic_vector; count: natural) return std_ulogic_vector is
    variable r: std_ulogic_vector(a'range):=(others=>'Z');
  begin
    for i in a'range loop
      case count is
        when 0 => r(i):='Z';
        when 1 => r(i):=resolved(std_ulogic_vector'(0=>a(i)));
        when 2 => r(i):=resolved(std_ulogic_vector'(a(i),b(i)));
        when 3 => r(i):=resolved(std_ulogic_vector'(a(i),b(i),c(i)));
        when 4 => r(i):=resolved(std_ulogic_vector'(a(i),b(i),c(i),d(i)));
        when others => assert false report "M31_DRIVER_COUNT" severity failure;
      end case;
    end loop;
    return r;
  end function;
end package body;
""" + "\n";
}
