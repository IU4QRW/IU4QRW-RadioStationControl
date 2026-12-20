! ft4_capi.f90 - C ABI per il decoder/encoder FT4 di WSJT-X 3.0.2 (GPLv3).
!
! ft4w_decode riproduce la chiamata di lib/decoder.f90 per FT4 (un solo passaggio su
! 21*3456 campioni = 6,048 s). Gli altri export servono a verificare il port C# bit per bit.
!
! NOTA: come per FT8 le routine WSJT-X usano variabili SAVE: non rientranti, un solo thread.
! gen_ft4wave calcola l'impulso GFSK alla prima chiamata con l'nsps di quella chiamata (in
! WSJT-X trasmissione e decodifica sono processi separati): qui ft4w_gen_ft4wave va usato
! solo a 12000 Hz (nsps 576, come subtractft4) e ft4w_gen_ft4wave_tx, che usa una copia
! separata della routine, solo a 48000 Hz (nsps 2304, come il modulatore di WSJT-X).

module ft4_capi
  use, intrinsic :: iso_c_binding
  use ft4_decode
  implicit none
  private

  integer, parameter :: NMAX4 = 21*3456
  integer, parameter :: NH1 = 1152
  integer, parameter :: NDMAX4 = NMAX4/18
  integer, parameter :: NSS4 = 32
  integer, parameter :: NN4 = 103

  abstract interface
     subroutine ft4w_callback(user, snr, dt, freq, sync, nap, qual, msg) bind(C)
       import :: c_ptr, c_int, c_float, c_char
       type(c_ptr), value :: user
       integer(c_int), value :: snr
       real(c_float), value :: dt
       real(c_float), value :: freq
       real(c_float), value :: sync
       integer(c_int), value :: nap
       real(c_float), value :: qual
       character(kind=c_char), dimension(*), intent(in) :: msg
     end subroutine ft4w_callback
  end interface

  type, extends(ft4_decoder) :: capi4_decoder
  end type capi4_decoder

  type(capi4_decoder), save :: g4
  procedure(ft4w_callback), pointer, save :: g4_cb => null()
  type(c_ptr), save :: g4_user
  integer, save :: g4_count = 0

  public :: ft4w_decode, ft4w_genft4, ft4w_tones_from_bits, ft4w_gen_ft4wave, ft4w_gen_ft4wave_tx, &
       ft4w_getcandidates4, ft4w_downsample, ft4w_sync4d, ft4w_bitmetrics, ft4w_subtractft4

contains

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

  subroutine on_decode4(this, sync, snr, dt, freq, decoded, nap, qual)
    class(ft4_decoder), intent(inout) :: this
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
    g4_count = g4_count + 1
    if (associated(g4_cb)) then
       call g4_cb(g4_user, int(snr, c_int), real(dt, c_float), real(freq, c_float), &
            real(sync, c_float), int(nap, c_int), real(qual, c_float), buf)
    end if
  end subroutine on_decode4

  ! Decodifica un periodo FT4 (72576 campioni int16 @ 12000 Hz, 6,048 s dall'inizio del periodo).
  function ft4w_decode(iwave, nfqso, nfa, nfb, ndepth, nqsoprog, lapcqonly, ncontest, &
       mycall, hiscall, cb, user) result(ndec) bind(C, name='ft4w_decode')
    integer(c_int16_t), intent(in) :: iwave(NMAX4)
    integer(c_int), value :: nfqso, nfa, nfb, ndepth, nqsoprog, lapcqonly, ncontest
    character(kind=c_char), intent(in) :: mycall(*), hiscall(*)
    type(c_funptr), value :: cb
    type(c_ptr), value :: user
    integer(c_int) :: ndec
    integer :: npatience, nthreads
    common/patience/npatience, nthreads
    character(len=12) :: mycall12, hiscall12
    integer*2 :: id2(NMAX4)

    npatience = 1
    nthreads = 1
    if (c_associated(cb)) then
       call c_f_procpointer(cb, g4_cb)
    else
       g4_cb => null()
    end if
    g4_user = user
    g4_count = 0
    call c2f(mycall, mycall12)
    call c2f(hiscall, hiscall12)
    id2 = iwave
    call g4%decode(on_decode4, id2, int(nqsoprog), int(nfqso), int(nfa), int(nfb), int(ndepth), &
         lapcqonly /= 0, int(ncontest), mycall12, hiscall12)
    ndec = int(g4_count, c_int)
    g4_cb => null()
  end function ft4w_decode

  ! genft4: msgsent 38 byte, msgbits 77, itone 103
  subroutine ft4w_genft4(msg, msgsent, msgbits, itone) bind(C, name='ft4w_genft4')
    character(kind=c_char), intent(in) :: msg(*)
    character(kind=c_char), intent(out) :: msgsent(38)
    integer(c_int8_t), intent(out) :: msgbits(77)
    integer(c_int), intent(out) :: itone(NN4)
    character(len=37) :: m, ms
    integer*1 :: mb(77)
    integer :: it(NN4), i
    call c2f(msg, m)
    mb = 0
    it = 0
    call genft4(m, 0, ms, mb, it)
    do i = 1, 37
       msgsent(i) = ms(i:i)
    end do
    msgsent(38) = c_null_char
    msgbits = mb
    itone = it
  end subroutine ft4w_genft4

  ! get_ft4_tones_from_77bits (msgbits non modificato all'esterno)
  subroutine ft4w_tones_from_bits(msgbits, itone) bind(C, name='ft4w_tones_from_bits')
    integer(c_int8_t), intent(in) :: msgbits(77)
    integer(c_int), intent(out) :: itone(NN4)
    integer*1 :: mb(77)
    integer :: it(NN4)
    mb = msgbits
    call get_ft4_tones_from_77bits(mb, it)
    itone = it
  end subroutine ft4w_tones_from_bits

  ! gen_ft4wave originale (solo nsps 576): icmplx 1 -> cwave, 0 -> wave
  subroutine ft4w_gen_ft4wave(itone, nsym, nsps, fsample, f0, icmplx, cwave, wave, nwave) &
       bind(C, name='ft4w_gen_ft4wave')
    integer(c_int), intent(in) :: itone(*)
    integer(c_int), value :: nsym, nsps, icmplx, nwave
    real(c_float), value :: fsample, f0
    complex(c_float_complex), intent(out) :: cwave(nwave)
    real(c_float), intent(out) :: wave(nwave)
    integer :: it(nsym)
    it = itone(1:nsym)
    call gen_ft4wave(it, int(nsym), int(nsps), fsample, f0, cwave, wave, int(icmplx), int(nwave))
  end subroutine ft4w_gen_ft4wave

  ! Copia della routine per la trasmissione (solo nsps 2304 a 48000 Hz)
  subroutine ft4w_gen_ft4wave_tx(itone, nsym, nsps, fsample, f0, wave, nwave) &
       bind(C, name='ft4w_gen_ft4wave_tx')
    integer(c_int), intent(in) :: itone(*)
    integer(c_int), value :: nsym, nsps, nwave
    real(c_float), value :: fsample, f0
    real(c_float), intent(out) :: wave(nwave)
    complex :: cdummy(1)
    integer :: it(nsym)
    it = itone(1:nsym)
    call gen_ft4wave_tx(it, int(nsym), int(nsps), fsample, f0, cdummy, wave, 0, int(nwave))
  end subroutine ft4w_gen_ft4wave_tx

  subroutine ft4w_getcandidates4(dd, fa, fb, syncmin, nfqso, maxcand, savg, candidate, ncand, sbase) &
       bind(C, name='ft4w_getcandidates4')
    real(c_float), intent(in) :: dd(NMAX4)
    real(c_float), value :: fa, fb, syncmin
    integer(c_int), value :: nfqso, maxcand
    real(c_float), intent(out) :: savg(NH1), sbase(NH1)
    real(c_float), intent(out) :: candidate(2, maxcand)
    integer(c_int), intent(out) :: ncand
    real :: d(NMAX4)
    integer :: nc
    d = dd
    savg = 0.
    sbase = 0.
    nc = 0
    call getcandidates4(d, fa, fb, syncmin, int(nfqso), int(maxcand), savg, candidate, nc, sbase)
    ncand = nc
  end subroutine ft4w_getcandidates4

  subroutine ft4w_downsample(dd, newdata, f0, c) bind(C, name='ft4w_downsample')
    real(c_float), intent(in) :: dd(NMAX4)
    integer(c_int), value :: newdata
    real(c_float), value :: f0
    complex(c_float_complex), intent(out) :: c(0:NDMAX4-1)
    real :: d(NMAX4)
    logical :: nd
    d = dd
    nd = newdata /= 0
    call ft4_downsample(d, nd, f0, c)
  end subroutine ft4w_downsample

  subroutine ft4w_sync4d(cd0, i0, ctwk, itwk, sync) bind(C, name='ft4w_sync4d')
    complex(c_float_complex), intent(in) :: cd0(0:NDMAX4-1)
    integer(c_int), value :: i0, itwk
    complex(c_float_complex), intent(in) :: ctwk(2*NSS4)
    real(c_float), intent(out) :: sync
    complex :: c(0:NDMAX4-1), t(2*NSS4)
    real :: s
    c = cd0
    t = ctwk
    call sync4d(c, int(i0), t, int(itwk), s)
    sync = s
  end subroutine ft4w_sync4d

  subroutine ft4w_bitmetrics(cd, bitmetrics, badsync) bind(C, name='ft4w_bitmetrics')
    complex(c_float_complex), intent(in) :: cd(0:NN4*NSS4-1)
    real(c_float), intent(out) :: bitmetrics(2*NN4, 3)
    integer(c_int), intent(out) :: badsync
    complex :: c(0:NN4*NSS4-1)
    real :: bm(2*NN4, 3)
    logical :: bad
    c = cd
    bm = 0.
    call get_ft4_bitmetrics(c, bm, bad)
    bitmetrics = bm
    badsync = merge(1, 0, bad)
  end subroutine ft4w_bitmetrics

  subroutine ft4w_subtractft4(dd, itone, f0, dt) bind(C, name='ft4w_subtractft4')
    real(c_float), intent(inout) :: dd(NMAX4)
    integer(c_int), intent(in) :: itone(NN4)
    real(c_float), value :: f0, dt
    integer :: it(NN4)
    it = itone
    call subtractft4(dd, it, f0, dt)
  end subroutine ft4w_subtractft4

end module ft4_capi
