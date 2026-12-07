-- m09-vhdl-native-rules-v1: explicit native 01XZ helpers, no weak-state coercion.
library ieee;
use ieee.std_logic_1164.all;
use ieee.numeric_std.all;
package chdl_rules is
  function chdl_native(a: std_ulogic) return boolean;
  function chdl_native(a: std_ulogic_vector) return boolean;
  function chdl_guard(a: std_ulogic) return std_ulogic;
  function chdl_guard(a: std_ulogic_vector) return std_ulogic_vector;
  function chdl_guard(a: boolean) return boolean;
  function chdl_bool(a: boolean) return std_ulogic;
  function chdl_not(a: std_ulogic) return std_ulogic;
  function chdl_not(a: std_ulogic_vector) return std_ulogic_vector;
  function chdl_not(a: boolean) return boolean;
  function chdl_and(a,b: std_ulogic) return std_ulogic;
  function chdl_and(a,b: std_ulogic_vector) return std_ulogic_vector;
  function chdl_and(a,b: boolean) return boolean;
  function chdl_or(a,b: std_ulogic) return std_ulogic;
  function chdl_or(a,b: std_ulogic_vector) return std_ulogic_vector;
  function chdl_or(a,b: boolean) return boolean;
  function chdl_xor(a,b: std_ulogic) return std_ulogic;
  function chdl_xor(a,b: std_ulogic_vector) return std_ulogic_vector;
  function chdl_xor(a,b: boolean) return boolean;
  function chdl_add(a,b: std_ulogic_vector) return std_ulogic_vector;
  function chdl_equal(a,b: std_ulogic) return std_ulogic;
  function chdl_equal(a,b: std_ulogic_vector) return std_ulogic;
  function chdl_exact(a,b: std_ulogic) return std_ulogic;
  function chdl_exact(a,b: std_ulogic_vector) return std_ulogic;
  function chdl_mux(c,a,b: std_ulogic) return std_ulogic;
  function chdl_mux(c: std_ulogic; a,b: std_ulogic_vector) return std_ulogic_vector;
  function chdl_is(a,state: std_ulogic) return boolean;
  function chdl_slice(a: std_ulogic_vector; high,low: natural) return std_ulogic_vector;
  function chdl_concat(a,b: std_ulogic_vector) return std_ulogic_vector;
  function chdl_zero(a: std_ulogic_vector; width: positive) return std_ulogic_vector;
  function chdl_sign(a: std_ulogic_vector; width: positive) return std_ulogic_vector;
  function chdl_truncate(a: std_ulogic_vector; width: positive) return std_ulogic_vector;
end package;
library ieee;
use ieee.std_logic_1164.all;
use ieee.numeric_std.all;
package body chdl_rules is
  function chdl_native(a: std_ulogic) return boolean is
  begin return a='0' or a='1' or a='X' or a='Z'; end function;
  function chdl_native(a: std_ulogic_vector) return boolean is
  begin for i in a'range loop if not chdl_native(a(i)) then return false; end if; end loop; return true; end function;
  function chdl_guard(a: std_ulogic) return std_ulogic is
  begin assert chdl_native(a) report "M09_DOMAIN|helper|scalar|" & std_ulogic'image(a) severity failure; return a; end function;
  function chdl_guard(a: std_ulogic_vector) return std_ulogic_vector is
    alias aa: std_ulogic_vector(a'length-1 downto 0) is a;
  begin assert a'length>=1 and a'length<=4096 and chdl_native(a) report "M09_DOMAIN|helper|vector" severity failure; return aa; end function;
  function chdl_guard(a: boolean) return boolean is
  begin return a; end function;
  function chdl_bool(a: boolean) return std_ulogic is
  begin if a then return '1'; else return '0'; end if; end function;
  function chdl_not(a: std_ulogic) return std_ulogic is
    variable aa: std_ulogic:=chdl_guard(a);
  begin if aa='0' then return '1'; elsif aa='1' then return '0'; else return 'X'; end if; end function;
  function chdl_not(a: boolean) return boolean is
  begin return not a; end function;
  function chdl_not(a: std_ulogic_vector) return std_ulogic_vector is
    variable r: std_ulogic_vector(a'length-1 downto 0):=chdl_guard(a);
  begin for i in r'range loop r(i):=chdl_not(r(i)); end loop; return r; end function;
  function chdl_and(a,b: std_ulogic) return std_ulogic is
    variable aa: std_ulogic:=chdl_guard(a); variable bb: std_ulogic:=chdl_guard(b);
  begin if aa='0' or bb='0' then return '0'; elsif aa='1' and bb='1' then return '1'; else return 'X'; end if; end function;
  function chdl_or(a,b: std_ulogic) return std_ulogic is
    variable aa: std_ulogic:=chdl_guard(a); variable bb: std_ulogic:=chdl_guard(b);
  begin if aa='1' or bb='1' then return '1'; elsif aa='0' and bb='0' then return '0'; else return 'X'; end if; end function;
  function chdl_xor(a,b: std_ulogic) return std_ulogic is
    variable aa: std_ulogic:=chdl_guard(a); variable bb: std_ulogic:=chdl_guard(b);
  begin if (aa='0' or aa='1') and (bb='0' or bb='1') then return aa xor bb; else return 'X'; end if; end function;
  function chdl_and(a,b: boolean) return boolean is
  begin return a and b; end function;
  function chdl_or(a,b: boolean) return boolean is
  begin return a or b; end function;
  function chdl_xor(a,b: boolean) return boolean is
  begin return a xor b; end function;
  function chdl_and(a,b: std_ulogic_vector) return std_ulogic_vector is
    variable aa: std_ulogic_vector(a'length-1 downto 0):=chdl_guard(a); variable bb: std_ulogic_vector(b'length-1 downto 0):=chdl_guard(b); variable r: std_ulogic_vector(a'length-1 downto 0);
  begin assert a'length=b'length report "M09_TYPE|and" severity failure; for i in r'range loop r(i):=chdl_and(aa(i),bb(i)); end loop; return r; end function;
  function chdl_or(a,b: std_ulogic_vector) return std_ulogic_vector is
    variable aa: std_ulogic_vector(a'length-1 downto 0):=chdl_guard(a); variable bb: std_ulogic_vector(b'length-1 downto 0):=chdl_guard(b); variable r: std_ulogic_vector(a'length-1 downto 0);
  begin assert a'length=b'length report "M09_TYPE|or" severity failure; for i in r'range loop r(i):=chdl_or(aa(i),bb(i)); end loop; return r; end function;
  function chdl_xor(a,b: std_ulogic_vector) return std_ulogic_vector is
    variable aa: std_ulogic_vector(a'length-1 downto 0):=chdl_guard(a); variable bb: std_ulogic_vector(b'length-1 downto 0):=chdl_guard(b); variable r: std_ulogic_vector(a'length-1 downto 0);
  begin assert a'length=b'length report "M09_TYPE|xor" severity failure; for i in r'range loop r(i):=chdl_xor(aa(i),bb(i)); end loop; return r; end function;
  function chdl_add(a,b: std_ulogic_vector) return std_ulogic_vector is
    variable aa: std_ulogic_vector(a'length-1 downto 0):=chdl_guard(a); variable bb: std_ulogic_vector(b'length-1 downto 0):=chdl_guard(b); variable r: std_ulogic_vector(a'length-1 downto 0); variable carry: std_ulogic:='0';
  begin
    assert a'length=b'length report "M09_TYPE|add" severity failure;
    for i in aa'range loop if (aa(i)/='0' and aa(i)/='1') or (bb(i)/='0' and bb(i)/='1') then r:=(others=>'X'); return r; end if; end loop;
    for i in 0 to r'length-1 loop r(i):=aa(i) xor bb(i) xor carry; carry:=(aa(i) and bb(i)) or ((aa(i) xor bb(i)) and carry); end loop; return r;
  end function;
  function chdl_equal(a,b: std_ulogic) return std_ulogic is
    variable aa: std_ulogic:=chdl_guard(a); variable bb: std_ulogic:=chdl_guard(b);
  begin if (aa='0' or aa='1') and (bb='0' or bb='1') then return chdl_bool(aa=bb); else return 'X'; end if; end function;
  function chdl_equal(a,b: std_ulogic_vector) return std_ulogic is
    variable aa: std_ulogic_vector(a'length-1 downto 0):=chdl_guard(a); variable bb: std_ulogic_vector(b'length-1 downto 0):=chdl_guard(b); variable unknown: boolean:=false;
  begin
    assert a'length=b'length report "M09_TYPE|equal" severity failure;
    for i in aa'range loop
      if (aa(i)='0' or aa(i)='1') and (bb(i)='0' or bb(i)='1') and aa(i)/=bb(i) then return '0'; end if;
      if (aa(i)/='0' and aa(i)/='1') or (bb(i)/='0' and bb(i)/='1') then unknown:=true; end if;
    end loop;
    if unknown then return 'X'; else return '1'; end if;
  end function;
  function chdl_exact(a,b: std_ulogic) return std_ulogic is
    variable aa: std_ulogic:=chdl_guard(a); variable bb: std_ulogic:=chdl_guard(b);
  begin return chdl_bool(aa=bb); end function;
  function chdl_exact(a,b: std_ulogic_vector) return std_ulogic is
    variable aa: std_ulogic_vector(a'length-1 downto 0):=chdl_guard(a); variable bb: std_ulogic_vector(b'length-1 downto 0):=chdl_guard(b);
  begin assert a'length=b'length report "M09_TYPE|exact" severity failure; return chdl_bool(aa=bb); end function;
  function chdl_mux(c,a,b: std_ulogic) return std_ulogic is
    variable cc: std_ulogic:=chdl_guard(c); variable aa: std_ulogic:=chdl_guard(a); variable bb: std_ulogic:=chdl_guard(b);
  begin if cc='1' then return aa; elsif cc='0' then return bb; elsif aa=bb then return aa; else return 'X'; end if; end function;
  function chdl_mux(c: std_ulogic; a,b: std_ulogic_vector) return std_ulogic_vector is
    variable cc: std_ulogic:=chdl_guard(c); variable aa: std_ulogic_vector(a'length-1 downto 0):=chdl_guard(a); variable bb: std_ulogic_vector(b'length-1 downto 0):=chdl_guard(b); variable r: std_ulogic_vector(a'length-1 downto 0);
  begin assert a'length=b'length report "M09_TYPE|mux" severity failure; for i in r'range loop r(i):=chdl_mux(cc,aa(i),bb(i)); end loop; return r; end function;
  function chdl_is(a,state: std_ulogic) return boolean is
    variable aa: std_ulogic:=chdl_guard(a); variable ss: std_ulogic:=chdl_guard(state);
  begin return aa=ss; end function;
  function chdl_slice(a: std_ulogic_vector; high,low: natural) return std_ulogic_vector is
    variable aa: std_ulogic_vector(a'length-1 downto 0):=chdl_guard(a); variable r: std_ulogic_vector(high-low downto 0);
  begin assert high<a'length and low<=high report "M09_TYPE|slice" severity failure; r:=aa(high downto low); return r; end function;
  function chdl_concat(a,b: std_ulogic_vector) return std_ulogic_vector is
    variable aa: std_ulogic_vector(a'length-1 downto 0):=chdl_guard(a); variable bb: std_ulogic_vector(b'length-1 downto 0):=chdl_guard(b); variable r: std_ulogic_vector(a'length+b'length-1 downto 0);
  begin assert r'length<=4096 report "M09_TYPE|concat" severity failure; r:=aa & bb; return r; end function;
  function chdl_zero(a: std_ulogic_vector; width: positive) return std_ulogic_vector is
    variable aa: std_ulogic_vector(a'length-1 downto 0):=chdl_guard(a); variable r: std_ulogic_vector(width-1 downto 0):=(others=>'0');
  begin assert width>=a'length and width<=4096 report "M09_TYPE|zero" severity failure; r(a'length-1 downto 0):=aa; return r; end function;
  function chdl_sign(a: std_ulogic_vector; width: positive) return std_ulogic_vector is
    variable aa: std_ulogic_vector(a'length-1 downto 0):=chdl_guard(a); variable r: std_ulogic_vector(width-1 downto 0):=(others=>aa(aa'left));
  begin assert width>=a'length and width<=4096 report "M09_TYPE|sign" severity failure; r(a'length-1 downto 0):=aa; return r; end function;
  function chdl_truncate(a: std_ulogic_vector; width: positive) return std_ulogic_vector is
    variable aa: std_ulogic_vector(a'length-1 downto 0):=chdl_guard(a); variable r: std_ulogic_vector(width-1 downto 0);
  begin assert width<=a'length and width<=4096 report "M09_TYPE|truncate" severity failure; r:=aa(width-1 downto 0); return r; end function;
end package body;
