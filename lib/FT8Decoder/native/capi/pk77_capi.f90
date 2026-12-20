! pk77_capi.f90 - azzeramento delle tabelle dei nominativi di packjt77 (solo per le prove).
!
! Le tabelle hash (calls10/12/22, recent_calls) sono condivise da tutti i modi nella DLL: un
! gruppo di prove che le riempie senza aggiornare il packer C# corrispondente farebbe divergere
! i gruppi successivi. pk77w_reset le riporta allo stato iniziale del modulo.

module pk77_capi
  use, intrinsic :: iso_c_binding
  use packjt77
  implicit none
  private
  public :: pk77w_reset

contains

  subroutine pk77w_reset() bind(C, name='pk77w_reset')
    calls10 = ''
    calls12 = ''
    calls22 = ''
    recent_calls = ''
    mycall13 = ''
    dxcall13 = ''
    dxbase = ''
    ihash22 = -1
    nzhash = 0
    calls10var = ''
    calls12var = ''
    calls22var = ''
    txcalls10var = ''
    txcalls12var = ''
    txcalls22var = ''
    recent_callsvar = ''
    last_callsvar = ''
    mycall13var = ''
    dxcall13var = ''
    mycall13_0var = ''
    dxcall13_0var = ''
    dxcall13_setvar = .false.
    mycall13_setvar = .false.
    ihash22var = -1
    itxhash22var = -1
    nlast_callsvar = 0
    nzhashvar = 0
    nztxhashvar = 0
  end subroutine pk77w_reset

end module pk77_capi
