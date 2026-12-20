! ft8_capi.f90 - C ABI per il decoder FT8 di WSJT-X (classico, single-thread).
!
! Riproduce esattamente la sequenza usata da jt9 quando decodifica un file:
! tre chiamate al decoder con nzhsym = 41, 47, 50 su copie del segnale
! azzerate oltre il punto corrispondente.
!
! Derivato da WSJT-X (lib/jt9.f90, lib/decoder.f90) - GPLv3.
!
! NOTA: il decoder WSJT-X usa variabili SAVE e moduli con stato globale
! (tabelle hash dei nominativi, decodifiche a7 dei periodi precedenti).
! Le funzioni qui esportate NON sono rientranti: chiamarle da un solo thread.

module ft8_capi
  use, intrinsic :: iso_c_binding
  use ft8_decode
  implicit none
  private

  integer, parameter :: NPTS = 15*12000
  integer, parameter :: NSTEP3456 = 3456

  abstract interface
     subroutine ft8w_callback(user, snr, dt, freq, sync, nap, qual, msg) bind(C)
       import :: c_ptr, c_int, c_float, c_char
       type(c_ptr), value :: user
       integer(c_int), value :: snr
       real(c_float), value :: dt
       real(c_float), value :: freq
       real(c_float), value :: sync
       integer(c_int), value :: nap
       real(c_float), value :: qual
       character(kind=c_char), dimension(*), intent(in) :: msg   ! 37 car. + NUL
     end subroutine ft8w_callback
  end interface

  type, extends(ft8_decoder) :: capi_decoder
  end type capi_decoder

  type(capi_decoder), save :: g_dec
  procedure(ft8w_callback), pointer, save :: g_cb => null()
  type(c_ptr), save :: g_user
  integer, save :: g_count = 0
  integer, save :: g_patience = 1          ! come jt9: FFTW_ESTIMATE_PATIENT
  integer(c_int16_t), save :: id2a(NPTS)

  public :: ft8w_decode, ft8w_version, ft8w_set_fft_patience

contains

  ! Callback invocata dal decoder WSJT-X per ogni messaggio nuovo.
  subroutine on_decode(this, sync, snr, dt, freq, decoded, nap, qual)
    class(ft8_decoder), intent(inout) :: this
    real, intent(in) :: sync
    integer, intent(in) :: snr
    real, intent(in) :: dt
    real, intent(in) :: freq
    character(len=37), intent(in) :: decoded
    integer, intent(in) :: nap
    real, intent(in) :: qual
    character(kind=c_char) :: buf(38)
    integer :: i

    do i = 1, 37
       buf(i) = decoded(i:i)
    end do
    buf(38) = c_null_char
    g_count = g_count + 1
    if (associated(g_cb)) then
       call g_cb(g_user, int(snr, c_int), real(dt, c_float), real(freq, c_float), &
            real(sync, c_float), int(nap, c_int), real(qual, c_float), buf)
    end if
  end subroutine on_decode

  ! Copia una stringa C terminata da NUL in una stringa Fortran a lunghezza fissa.
  subroutine c2f(src, dst)
    character(kind=c_char), intent(in) :: src(*)
    character(len=*), intent(out) :: dst
    integer :: i
    dst = ' '
    do i = 1, len(dst)
       if (src(i) == c_null_char) exit
       dst(i:i) = src(i)
    end do
  end subroutine c2f

  ! Imposta la "patience" FFTW (0=ESTIMATE, 1=ESTIMATE_PATIENT, 2=MEASURE,
  ! 3=PATIENT, 4=EXHAUSTIVE). Va chiamata prima della prima decodifica.
  subroutine ft8w_set_fft_patience(patience) bind(C, name='ft8w_set_fft_patience')
    integer(c_int), value :: patience
    g_patience = patience
  end subroutine ft8w_set_fft_patience

  function ft8w_version() result(v) bind(C, name='ft8w_version')
    integer(c_int) :: v
    v = 30002                               ! WSJT-X 3.0.2, API v1
  end function ft8w_version

  ! Decodifica un periodo FT8 di 15 s (180000 campioni int16 @ 12000 Hz).
  !   nutc     : orario hhmmss del periodo (determina pari/dispari per a7)
  !   nfqso    : frequenza RX (Hz) - priorita' e decodifica AP
  !   nfa,nfb  : banda di ricerca (Hz), tipicamente 200..4000
  !   ndepth   : 1=Fast, 2=Normal, 3=Deep
  !   lapon    : 1 = abilita decodifica a priori (AP, a7, a8)
  !   nqsoprog : stato QSO (0..5) per la scelta delle ipotesi AP
  !   mycall, hiscall, hisgrid : stringhe C (possono essere vuote)
  !   cb, user : callback e puntatore utente
  ! Ritorna il numero di messaggi decodificati.
  function ft8w_decode(iwave, nutc, nfqso, nfa, nfb, ndepth, lapon, nqsoprog, &
       mycall, hiscall, hisgrid, cb, user) result(ndec) bind(C, name='ft8w_decode')
    integer(c_int16_t), intent(in) :: iwave(NPTS)
    integer(c_int), value :: nutc, nfqso, nfa, nfb, ndepth, lapon, nqsoprog
    character(kind=c_char), intent(in) :: mycall(*), hiscall(*), hisgrid(*)
    type(c_funptr), value :: cb
    type(c_ptr), value :: user
    integer(c_int) :: ndec

    integer :: npatience, nthreads
    common/patience/npatience, nthreads
    character(len=12) :: mycall12, hiscall12
    character(len=6) :: hisgrid6
    logical :: newdat, ltry_a8
    logical(1) :: ldiskdat
    integer :: nearly, istage, n

    npatience = g_patience
    nthreads = 1

    if (c_associated(cb)) then
       call c_f_procpointer(cb, g_cb)
    else
       g_cb => null()
    end if
    g_user = user
    g_count = 0

    call c2f(mycall, mycall12)
    call c2f(hiscall, hiscall12)
    call c2f(hisgrid, hisgrid6)

    ldiskdat = .true.
    ltry_a8 = .true.

    ! Stessa sequenza di jt9.f90 per FT8 da disco: 41, 47, 50
    do istage = 1, 3
       select case (istage)
       case (1); nearly = 41
       case (2); nearly = 47
       case default; nearly = 50
       end select
       n = nearly*NSTEP3456
       id2a(1:n) = iwave(1:n)
       id2a(n+1:) = 0
       newdat = .true.
       call g_dec%decode(on_decode, id2a, int(nqsoprog), int(nfqso), int(nfqso), &
            newdat, int(nutc), int(nfa), int(nfb), nearly, int(ndepth), 0.0, 0,   &
            .false., lapon /= 0, ltry_a8, .false., 75, mycall12, hiscall12,      &
            hisgrid6, ldiskdat)
    end do

    ndec = int(g_count, c_int)
    g_cb => null()
  end function ft8w_decode

end module ft8_capi
