! fst4_capi.f90 - C ABI per il decoder/encoder FST4 e FST4W di WSJT-X 3.0.2 (GPLv3).
!
! fst4w_decode riproduce la chiamata di lib/decoder.f90 (nmode 240 FST4, 241/242 FST4W).
! Gli altri export servono a verificare il port C# stadio per stadio.
!
! NOTA: fst4_decode usa variabili SAVE (apbits, lista wcalls di FST4W): non rientrante, un
! solo thread. La lista dei nominativi FST4W e' letta da data_dir/fst4w_calls.txt alla prima
! chiamata e riscritta quando cambia: fst4w_set_dir sceglie la cartella (temporanea).

module fst4_capi
  use, intrinsic :: iso_c_binding
  use fst4_decode
  use prog_args, only: data_dir, temp_dir
  implicit none
  private

  integer, parameter :: NMAXF = 30*60*12000

  abstract interface
     subroutine fst4w_callback(user, nutc, nsnr, dt, freq, nap, qual, msg) bind(C)
       import :: c_ptr, c_int, c_float, c_char
       type(c_ptr), value :: user
       integer(c_int), value :: nutc
       integer(c_int), value :: nsnr
       real(c_float), value :: dt
       real(c_float), value :: freq
       integer(c_int), value :: nap
       real(c_float), value :: qual
       character(kind=c_char), dimension(*), intent(in) :: msg
     end subroutine fst4w_callback
  end interface

  type, extends(fst4_decoder) :: capif_decoder
  end type capif_decoder

  type(capif_decoder), save :: gf
  procedure(fst4w_callback), pointer, save :: gf_cb => null()
  type(c_ptr), save :: gf_user
  integer, save :: gf_count = 0
  integer*2, save :: gf_wave(NMAXF)

  public :: fst4w_set_dir, fst4w_decode, fst4w_genfst4, fst4w_tones_from_bits, fst4w_gen_wave, &
       fst4w_crc24, fst4w_encode101, fst4w_encode74, fst4w_decode101, fst4w_decode74, &
       fst4w_bitmetrics, fst4w_bigfft, fst4w_candidates, fst4w_downsample, fst4w_sync_search, &
       fst4w_sync, fst4w_baseline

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

  subroutine f2c(src, dst)
    character(len=*), intent(in) :: src
    character(kind=c_char), intent(out) :: dst(*)
    integer :: i
    do i = 1, len(src)
       dst(i) = src(i:i)
    end do
    dst(len(src)+1) = c_null_char
  end subroutine f2c

  ! Cartella per fst4w_calls.txt (e per i file diagnostici, che non devono esistere)
  subroutine fst4w_set_dir(dir) bind(C, name='fst4w_set_dir')
    character(kind=c_char), intent(in) :: dir(*)
    character(len=500) :: d
    call c2f(dir, d)
    data_dir = d
    temp_dir = d
  end subroutine fst4w_set_dir

  subroutine on_decodef(this, nutc, sync, nsnr, dt, freq, decoded, nap, qual, ntrperiod, fmid, w50)
    class(fst4_decoder), intent(inout) :: this
    integer, intent(in) :: nutc
    real, intent(in) :: sync
    integer, intent(in) :: nsnr
    real, intent(in) :: dt
    real, intent(in) :: freq
    character(len=37), intent(in) :: decoded
    integer, intent(in) :: nap
    real, intent(in) :: qual
    integer, intent(in) :: ntrperiod
    real, intent(in) :: fmid
    real, intent(in) :: w50
    character(kind=c_char) :: buf(38)
    call f2c(decoded, buf)
    gf_count = gf_count + 1
    if (associated(gf_cb)) then
       call gf_cb(gf_user, int(nutc, c_int), int(nsnr, c_int), real(dt, c_float), real(freq, c_float), &
            int(nap, c_int), real(qual, c_float), buf)
    end if
  end subroutine on_decodef

  ! Decodifica un periodo FST4/FST4W: npts campioni int16 @ 12000 Hz (il resto vale 0).
  ! iwspr 0 = FST4, 1 = FST4W. ndepth 1..3 (iand(ndepth,3) come decoder.f90).
  function fst4w_decode(iwave, npts, nutc, nqsoprog, nfa, nfb, nfqso, ndepth, ntrperiod, nexp_decode, &
       ntol, emedelay, lapcqonly, mycall, hiscall, iwspr, lprinthash22, cb, user) result(ndec) &
       bind(C, name='fst4w_decode')
    integer(c_int16_t), intent(in) :: iwave(*)
    integer(c_int), value :: npts, nutc, nqsoprog, nfa, nfb, nfqso, ndepth, ntrperiod, nexp_decode, ntol
    real(c_float), value :: emedelay
    integer(c_int), value :: lapcqonly, iwspr, lprinthash22
    character(kind=c_char), intent(in) :: mycall(*), hiscall(*)
    type(c_funptr), value :: cb
    type(c_ptr), value :: user
    integer(c_int) :: ndec
    character(len=12) :: mycall12, hiscall12
    integer :: n

    if (c_associated(cb)) then
       call c_f_procpointer(cb, gf_cb)
    else
       gf_cb => null()
    end if
    gf_user = user
    gf_count = 0
    call c2f(mycall, mycall12)
    call c2f(hiscall, hiscall12)
    n = min(int(npts), NMAXF)
    gf_wave(1:n) = iwave(1:n)
    if (n < NMAXF) gf_wave(n+1:) = 0
    call gf%decode(on_decodef, gf_wave, int(nutc), int(nqsoprog), int(nfa), int(nfb), int(nfqso), &
         int(ndepth), int(ntrperiod), int(nexp_decode), int(ntol), real(emedelay), .false., &
         lapcqonly /= 0, mycall12, hiscall12, int(iwspr), lprinthash22 /= 0)
    ndec = int(gf_count, c_int)
    gf_cb => null()
  end function fst4w_decode

  ! genfst4: msgbits(101), itone(160), msgsent 38 byte; iwspr in/out
  subroutine fst4w_genfst4(msg, ichk, msgsent, msgbits, itone, iwspr) bind(C, name='fst4w_genfst4')
    character(kind=c_char), intent(in) :: msg(*)
    integer(c_int), value :: ichk
    character(kind=c_char), intent(out) :: msgsent(38)
    integer(c_int8_t), intent(out) :: msgbits(101)
    integer(c_int), intent(out) :: itone(160)
    integer(c_int), intent(inout) :: iwspr
    character(len=37) :: m, ms
    integer :: it(160), iw
    integer*1 :: mb(101)
    call c2f(msg, m)
    it = 0
    mb = 0
    ms = ' '
    iw = iwspr
    call genfst4(m, int(ichk), ms, mb, it, iw)
    call f2c(ms, msgsent)
    msgbits = mb
    itone = it
    iwspr = iw
  end subroutine fst4w_genfst4

  subroutine fst4w_tones_from_bits(msgbits, itone, iwspr) bind(C, name='fst4w_tones_from_bits')
    integer(c_int8_t), intent(in) :: msgbits(101)
    integer(c_int), intent(out) :: itone(160)
    integer(c_int), value :: iwspr
    integer :: it(160), iw
    integer*1 :: mb(101)
    mb = msgbits
    iw = iwspr
    it = 0
    call get_fst4_tones_from_bits(mb, it, iw)
    itone = it
  end subroutine fst4w_tones_from_bits

  subroutine fst4w_gen_wave(itone, nsym, nsps, nwave, fsample, hmod, f0, icmplx, cwave, wave) &
       bind(C, name='fst4w_gen_wave')
    integer(c_int), value :: nsym, nsps, nwave, hmod, icmplx
    integer(c_int), intent(in) :: itone(nsym)
    real(c_float), value :: fsample, f0
    complex(c_float_complex), intent(inout) :: cwave(nwave)
    real(c_float), intent(inout) :: wave(nwave)
    integer :: it(nsym)
    it = itone
    call gen_fst4wave(it, int(nsym), int(nsps), int(nwave), real(fsample), int(hmod), real(f0), &
         int(icmplx), cwave, wave)
  end subroutine fst4w_gen_wave

  function fst4w_crc24(mc, n) result(ncrc) bind(C, name='fst4w_crc24')
    integer(c_int), value :: n
    integer(c_int8_t), intent(in) :: mc(n)
    integer(c_int) :: ncrc
    integer*1 :: m(n)
    integer :: nc
    m = mc
    call get_crc24(m, int(n), nc)
    ncrc = nc
  end function fst4w_crc24

  subroutine fst4w_encode101(msg, cw) bind(C, name='fst4w_encode101')
    integer(c_int8_t), intent(in) :: msg(101)
    integer(c_int8_t), intent(out) :: cw(240)
    integer*1 :: m(101), c(240)
    m = msg
    call encode240_101(m, c)
    cw = c
  end subroutine fst4w_encode101

  subroutine fst4w_encode74(msg, cw) bind(C, name='fst4w_encode74')
    integer(c_int8_t), intent(in) :: msg(74)
    integer(c_int8_t), intent(out) :: cw(240)
    integer*1 :: m(74), c(240)
    m = msg
    call encode240_74(m, c)
    cw = c
  end subroutine fst4w_encode74

  subroutine fst4w_decode101(llr, keff, maxosd, norder, apmask, message, cw, ntype, nharderror, dmin) &
       bind(C, name='fst4w_decode101')
    real(c_float), intent(in) :: llr(240)
    integer(c_int), value :: keff, maxosd, norder
    integer(c_int8_t), intent(in) :: apmask(240)
    integer(c_int8_t), intent(out) :: message(101), cw(240)
    integer(c_int), intent(out) :: ntype, nharderror
    real(c_float), intent(out) :: dmin
    real :: l(240), dm
    integer*1 :: am(240), m(101), c(240)
    integer :: nt, nh
    l = llr
    am = apmask
    m = 0
    c = 0
    nt = 0
    nh = 0
    dm = 0
    call decode240_101(l, int(keff), int(maxosd), int(norder), am, m, c, nt, nh, dm)
    message = m
    cw = c
    ntype = nt
    nharderror = nh
    dmin = dm
  end subroutine fst4w_decode101

  subroutine fst4w_decode74(llr, keff, maxosd, norder, apmask, message, cw, ntype, nharderror, dmin) &
       bind(C, name='fst4w_decode74')
    real(c_float), intent(in) :: llr(240)
    integer(c_int), value :: keff, maxosd, norder
    integer(c_int8_t), intent(in) :: apmask(240)
    integer(c_int8_t), intent(out) :: message(74), cw(240)
    integer(c_int), intent(out) :: ntype, nharderror
    real(c_float), intent(out) :: dmin
    real :: l(240), dm
    integer*1 :: am(240), m(74), c(240)
    integer :: nt, nh
    l = llr
    am = apmask
    m = 0
    c = 0
    nt = 0
    nh = 0
    dm = 0
    call decode240_74(l, int(keff), int(maxosd), int(norder), am, m, c, nt, nh, dm)
    message = m
    cw = c
    ntype = nt
    nharderror = nh
    dmin = dm
  end subroutine fst4w_decode74

  ! cd(0:160*nss-1); bitmetrics(320,4); s4(0:3,160)
  subroutine fst4w_bitmetrics(cd, nss, bitmetrics, s4, nsync_qual, badsync) bind(C, name='fst4w_bitmetrics')
    integer(c_int), value :: nss
    complex(c_float_complex), intent(in) :: cd(0:160*nss-1)
    real(c_float), intent(out) :: bitmetrics(320,4), s4(0:3,160)
    integer(c_int), intent(out) :: nsync_qual, badsync
    complex :: c(0:160*nss-1)
    real :: bm(320,4), s(0:3,160)
    integer :: nq
    logical :: bad
    c = cd
    bm = 0
    s = 0
    nq = 0
    call get_fst4_bitmetrics(c, int(nss), bm, s, nq, bad)
    bitmetrics = bm
    s4 = s
    nsync_qual = nq
    badsync = merge(1, 0, bad)
  end subroutine fst4w_bitmetrics

  ! blanker + four2a r2c: iwave(nfft1) in/out (il blanker cambia -32768), c_bigfft(0:nfft1/2).
  ! c_bigfft deve essere allineato come un allocatable Fortran (four2a pianifica sull'indirizzo).
  subroutine fst4w_bigfft(iwave, nfft1, ndropmax, npct, c_bigfft) bind(C, name='fst4w_bigfft')
    integer(c_int), value :: nfft1, ndropmax, npct
    integer(c_int16_t), intent(inout) :: iwave(nfft1)
    complex(c_float_complex), intent(inout) :: c_bigfft(0:nfft1/2)
    call blanker(iwave, int(nfft1), int(ndropmax), int(npct), c_bigfft)
    call four2a(c_bigfft, int(nfft1), 1, -1, 0)
  end subroutine fst4w_bigfft

  subroutine fst4w_candidates(c_bigfft, nfft1, nsps, hmod, fs, fa, fb, nfa, nfb, minsync, ncand, &
       candidates) bind(C, name='fst4w_candidates')
    integer(c_int), value :: nfft1, nsps, hmod, nfa, nfb
    complex(c_float_complex), intent(in) :: c_bigfft(0:nfft1/2)
    real(c_float), value :: fs, fa, fb, minsync
    integer(c_int), intent(out) :: ncand
    real(c_float), intent(out) :: candidates(200,5)
    real :: cand(200,5)
    integer :: nc
    nc = 0
    cand = 0
    call get_candidates_fst4(c_bigfft, int(nfft1), int(nsps), int(hmod), real(fs), real(fa), real(fb), &
         int(nfa), int(nfb), real(minsync), nc, cand)
    ncand = nc
    candidates = cand
  end subroutine fst4w_candidates

  ! c1(0:nfft1/ndown-1) allineato (four2a c2c)
  subroutine fst4w_downsample(c_bigfft, nfft1, ndown, f0, sigbw, c1) bind(C, name='fst4w_downsample')
    integer(c_int), value :: nfft1, ndown
    complex(c_float_complex), intent(in) :: c_bigfft(0:nfft1/2)
    real(c_float), value :: f0, sigbw
    complex(c_float_complex), intent(inout) :: c1(0:nfft1/ndown-1)
    call fst4_downsample(c_bigfft, int(nfft1), int(ndown), real(f0), real(sigbw), c1)
  end subroutine fst4w_downsample

  subroutine fst4w_sync_search(c2, nfft2, hmod, fs2, nss, ntrperiod, nsyncoh, emedelay, sbest, fcbest, &
       isbest) bind(C, name='fst4w_sync_search')
    integer(c_int), value :: nfft2, hmod, nss, ntrperiod, nsyncoh
    complex(c_float_complex), intent(in) :: c2(0:nfft2-1)
    real(c_float), value :: fs2, emedelay
    real(c_float), intent(out) :: sbest, fcbest
    integer(c_int), intent(inout) :: isbest
    real :: sb, fcb
    integer :: isb
    isb = isbest
    fcb = 0
    sb = 0
    call fst4_sync_search(c2, int(nfft2), int(hmod), real(fs2), int(nss), int(ntrperiod), int(nsyncoh), &
         real(emedelay), sb, fcb, isb)
    sbest = sb
    fcbest = fcb
    isbest = isb
  end subroutine fst4w_sync_search

  function fst4w_sync(cd0, i0, f0, hmod, ncoh, np, nss, ntr, fs) result(sync) bind(C, name='fst4w_sync')
    integer(c_int), value :: i0, hmod, ncoh, np, nss, ntr
    complex(c_float_complex), intent(in) :: cd0(0:np-1)
    real(c_float), value :: f0, fs
    real(c_float) :: sync
    real :: s
    call sync_fst4(cd0, int(i0), real(f0), int(hmod), int(ncoh), int(np), int(nss), int(ntr), real(fs), s)
    sync = s
  end function fst4w_sync

  subroutine fst4w_baseline(s, np, ia, ib, npct, sbase) bind(C, name='fst4w_baseline')
    integer(c_int), value :: np, ia, ib, npct
    real(c_float), intent(in) :: s(np)
    real(c_float), intent(out) :: sbase(np)
    real :: ss(np), sb(np)
    ss = s
    sb = 0
    call fst4_baseline(ss, int(np), int(ia), int(ib), int(npct), sb)
    sbase = sb
  end subroutine fst4w_baseline

end module fst4_capi
