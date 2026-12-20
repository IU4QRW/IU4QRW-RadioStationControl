! ft8_capi_test.f90 - Export di riferimento per verificare il port C# bit per bit.
! Chiamano direttamente le routine originali di WSJT-X 3.0.2 (GPLv3).

module ft8_capi_test
  use, intrinsic :: iso_c_binding
  implicit none
  private
  public :: ft8w_pack77, ft8w_unpack77, ft8w_set_calls, ft8w_encode174_91, ft8w_decode174_91, ft8w_sync8, &
       ft8w_ft8apset, ft8w_ft8b, ft8w_subtractft8, ft8w_gen_ft8wave, ft8w_a7d, ft8w_a8d, &
       ft8w_genft8, ft8w_gen_ft8wave_real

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

  ! Imposta mycall13 e dxcall13 del modulo packjt77
  subroutine ft8w_set_calls(mycall, dxcall) bind(C, name='ft8w_set_calls')
    use packjt77, only: mycall13, dxcall13
    character(kind=c_char), intent(in) :: mycall(*), dxcall(*)
    call c2f(mycall, mycall13)
    call c2f(dxcall, dxcall13)
  end subroutine ft8w_set_calls

  ! msg: stringa C (max 37); c77: 78 byte in uscita ('0'/'1'/'*' + NUL)
  subroutine ft8w_pack77(msg, i3, n3, c77) bind(C, name='ft8w_pack77')
    use packjt77, only: pack77
    character(kind=c_char), intent(in) :: msg(*)
    integer(c_int), intent(inout) :: i3, n3
    character(kind=c_char), intent(out) :: c77(78)
    character(len=37) :: m
    character(len=77) :: c
    integer :: i, ii3, nn3
    call c2f(msg, m)
    c = repeat(' ', 77)
    ii3 = i3
    nn3 = n3
    call pack77(m, ii3, nn3, c)
    i3 = ii3
    n3 = nn3
    do i = 1, 77
       c77(i) = c(i:i)
    end do
    c77(78) = c_null_char
  end subroutine ft8w_pack77

  ! c77: 77 caratteri '0'/'1'; msg: 38 byte in uscita
  subroutine ft8w_unpack77(c77, nrx, msg, success) bind(C, name='ft8w_unpack77')
    use packjt77, only: unpack77
    character(kind=c_char), intent(in) :: c77(77)
    integer(c_int), value :: nrx
    character(kind=c_char), intent(out) :: msg(38)
    integer(c_int), intent(out) :: success
    character(len=77) :: c
    character(len=37) :: m
    logical :: ok
    integer :: i
    do i = 1, 77
       c(i:i) = c77(i)
    end do
    call unpack77(c, int(nrx), m, ok)
    do i = 1, 37
       msg(i) = m(i:i)
    end do
    msg(38) = c_null_char
    success = merge(1, 0, ok)
  end subroutine ft8w_unpack77

  subroutine ft8w_encode174_91(msg77, codeword) bind(C, name='ft8w_encode174_91')
    integer(c_int8_t), intent(in) :: msg77(77)
    integer(c_int8_t), intent(out) :: codeword(174)
    integer*1 :: m(77), cw(174)
    m = msg77
    call encode174_91(m, cw)
    codeword = cw
  end subroutine ft8w_encode174_91

  subroutine ft8w_decode174_91(llr, keff, maxosd, norder, apmask, message91, cw, ntype, &
       nharderror, dmin) bind(C, name='ft8w_decode174_91')
    real(c_float), intent(in) :: llr(174)
    integer(c_int), value :: keff, maxosd, norder
    integer(c_int8_t), intent(in) :: apmask(174)
    integer(c_int8_t), intent(out) :: message91(91), cw(174)
    integer(c_int), intent(out) :: ntype, nharderror
    real(c_float), intent(out) :: dmin
    real :: l(174), d
    integer*1 :: ap(174), m91(91), c(174)
    integer :: mo, no, nt, nh
    l = llr
    ap = apmask
    mo = maxosd
    no = norder
    d = 0.0
    nt = 0
    nh = -1
    m91 = 0
    c = 0
    call decode174_91(l, int(keff), mo, no, ap, m91, c, nt, nh, d)
    message91 = m91
    cw = c
    ntype = nt
    nharderror = nh
    dmin = d
  end subroutine ft8w_decode174_91

  ! sync8 su dd(180000). nfa/nfb sono in/out (get_spectrum_baseline li corregge).
  ! candidate(3,maxcand): freq, dt, sync. sbase(1920).
  subroutine ft8w_sync8(dd, nfa, nfb, syncmin, nfqso, maxcand, candidate, ncand, sbase) &
       bind(C, name='ft8w_sync8')
    real(c_float), intent(in) :: dd(180000)
    integer(c_int), intent(inout) :: nfa, nfb
    real(c_float), value :: syncmin
    integer(c_int), value :: nfqso, maxcand
    real(c_float), intent(out) :: candidate(3, maxcand)
    integer(c_int), intent(out) :: ncand
    real(c_float), intent(out) :: sbase(1920)
    external sync8
    real :: d(180000), sm, cand(3, maxcand), sb(1920)
    integer :: ifa, ifb, nq, mc, nc
    d = dd
    ifa = nfa
    ifb = nfb
    sm = syncmin
    nq = nfqso
    mc = maxcand
    cand = 0.
    sb = 0.
    nc = 0
    call sync8(d, 180000, ifa, ifb, sm, nq, mc, cand, nc, sb)
    nfa = ifa
    nfb = ifb
    candidate = cand
    ncand = nc
    sbase = sb
  end subroutine ft8w_sync8

  subroutine ft8w_ft8apset(mycall, hiscall, ncontest, apsym, aph10) bind(C, name='ft8w_ft8apset')
    character(kind=c_char), intent(in) :: mycall(*), hiscall(*)
    integer(c_int), value :: ncontest
    integer(c_int), intent(out) :: apsym(58), aph10(10)
    character(len=12) :: my12, his12
    integer :: ap(58), a10(10)
    call c2f(mycall, my12)
    call c2f(hiscall, his12)
    call ft8apset(my12, his12, int(ncontest), ap, a10)
    apsym = ap
    aph10 = a10
  end subroutine ft8w_ft8apset

  ! ft8b su un candidato. dd0(180000) puo' essere modificato (lsubtract). f1 e xdt in/out.
  subroutine ft8w_ft8b(dd0, newdat, nqsoprogress, nfqso, nftx, ndepth, nzhsym, lapon, lapcqonly, &
       napwid, lsubtract, nagain, ncontest, imetric, mycall, hiscall, f1, xdt, xbase, apsym, aph10, &
       iaptype, nharderrors, dmin, nbadcrc, ipass, msg37, xsnr, itone) bind(C, name='ft8w_ft8b')
    real(c_float), intent(inout) :: dd0(180000)
    integer(c_int), intent(inout) :: newdat
    integer(c_int), value :: nqsoprogress, nfqso, nftx, ndepth, nzhsym, lapon, lapcqonly, napwid, &
         lsubtract, nagain, ncontest, imetric
    character(kind=c_char), intent(in) :: mycall(*), hiscall(*)
    real(c_float), intent(inout) :: f1, xdt
    real(c_float), value :: xbase
    integer(c_int), intent(in) :: apsym(58), aph10(10)
    integer(c_int), intent(out) :: iaptype, nharderrors, nbadcrc, ipass
    real(c_float), intent(out) :: dmin, xsnr
    character(kind=c_char), intent(out) :: msg37(38)
    integer(c_int), intent(out) :: itone(79)
    character(len=12) :: my12, his12
    character(len=37) :: m
    logical :: ln, la, lacq, ls, lag
    integer :: ap(58), a10(10), it(79), nap, nh, nb, ip
    real :: ff1, fxdt, dm, xs
    integer :: i
    call c2f(mycall, my12)
    call c2f(hiscall, his12)
    ln = newdat /= 0
    la = lapon /= 0
    lacq = lapcqonly /= 0
    ls = lsubtract /= 0
    lag = nagain /= 0
    ap = apsym
    a10 = aph10
    ff1 = f1
    fxdt = xdt
    m = repeat(' ', 37)
    it = 0
    nap = 0
    nh = -1
    nb = 1
    ip = 0
    dm = 0.
    xs = 0.
    call ft8b(dd0, ln, int(nqsoprogress), int(nfqso), int(nftx), int(ndepth), int(nzhsym), la, lacq, &
         int(napwid), ls, lag, int(ncontest), int(imetric), nap, my12, his12, ff1, fxdt, xbase, ap, a10, &
         nh, dm, nb, ip, m, xs, it)
    newdat = merge(1, 0, ln)
    f1 = ff1
    xdt = fxdt
    iaptype = nap
    nharderrors = nh
    dmin = dm
    nbadcrc = nb
    ipass = ip
    xsnr = xs
    itone = it
    do i = 1, 37
       msg37(i) = m(i:i)
    end do
    msg37(38) = c_null_char
  end subroutine ft8w_ft8b

  ! subtractft8: sottrae da dd0(180000) il segnale con toni itone(79), frequenza f0, inizio dt.
  subroutine ft8w_subtractft8(dd0, itone, f0, dt, lrefinedt) bind(C, name='ft8w_subtractft8')
    real(c_float), intent(inout) :: dd0(180000)
    integer(c_int), intent(in) :: itone(79)
    real(c_float), value :: f0, dt
    integer(c_int), value :: lrefinedt
    integer :: it(79)
    real :: ff0, fdt
    logical :: lr
    it = itone
    ff0 = f0
    fdt = dt
    lr = lrefinedt /= 0
    call subtractft8(dd0, it, ff0, fdt, lr)
  end subroutine ft8w_subtractft8

  ! gen_ft8wave in modalita' complessa: cwave(nwave) interleaved.
  subroutine ft8w_gen_ft8wave(itone, nsym, nsps, bt, fsample, f0, cwave, nwave) &
       bind(C, name='ft8w_gen_ft8wave')
    integer(c_int), value :: nsym, nsps, nwave
    integer(c_int), intent(in) :: itone(nsym)
    real(c_float), value :: bt, fsample, f0
    complex(c_float_complex), intent(out) :: cwave(nwave)
    integer :: it(nsym), ns, np, nw
    real :: b, fs, ff0, xjunk(1)
    complex :: cw(nwave)
    it = itone
    ns = nsym
    np = nsps
    nw = nwave
    b = bt
    fs = fsample
    ff0 = f0
    call gen_ft8wave(it, ns, np, b, fs, ff0, cw, xjunk, 1, nw)
    cwave = cw
  end subroutine ft8w_gen_ft8wave

  ! genft8(msg, i3, n3, msgsent, msgbits, itone): msgsent 38 byte, msgbits 77, itone 79.
  subroutine ft8w_genft8(msg, i3, n3, msgsent, msgbits, itone) bind(C, name='ft8w_genft8')
    character(kind=c_char), intent(in) :: msg(*)
    integer(c_int), intent(out) :: i3, n3
    character(kind=c_char), intent(out) :: msgsent(38)
    integer(c_int8_t), intent(out) :: msgbits(77)
    integer(c_int), intent(out) :: itone(79)
    character(len=37) :: m, ms
    integer(1) :: bits(77)
    integer :: it(79), ii3, nn3, i
    call c2f(msg, m)
    call genft8(m, ii3, nn3, ms, bits, it)
    i3 = ii3
    n3 = nn3
    do i = 1, 37
       msgsent(i) = ms(i:i)
    end do
    msgsent(38) = c_null_char
    msgbits = bits
    itone = it
  end subroutine ft8w_genft8

  ! gen_ft8wave in modalita' reale (quella usata da WSJT-X per trasmettere).
  subroutine ft8w_gen_ft8wave_real(itone, nsym, nsps, bt, fsample, f0, wave, nwave) &
       bind(C, name='ft8w_gen_ft8wave_real')
    integer(c_int), value :: nsym, nsps, nwave
    integer(c_int), intent(in) :: itone(nsym)
    real(c_float), value :: bt, fsample, f0
    real(c_float), intent(out) :: wave(nwave)
    integer :: it(nsym), ns, np, nw
    real :: b, fs, ff0
    complex :: cjunk(1)
    real, allocatable :: w(:)
    allocate(w(nwave))
    it = itone
    ns = nsym
    np = nsps
    nw = nwave
    b = bt
    fs = fsample
    ff0 = f0
    call gen_ft8wave(it, ns, np, b, fs, ff0, cjunk, w, 0, nw)
    wave = w
  end subroutine ft8w_gen_ft8wave_real
  ! ft8_a7d. newdat, xdt, f1 in/out.
  subroutine ft8w_a7d(dd0, newdat, call1, call2, grid4, xdt, f1, xbase, nharderrors, dmin, msg37, xsnr) &
       bind(C, name='ft8w_a7d')
    use ft8_a7, only: ft8_a7d
    real(c_float), intent(in) :: dd0(180000)
    integer(c_int), intent(inout) :: newdat
    character(kind=c_char), intent(in) :: call1(*), call2(*), grid4(*)
    real(c_float), intent(inout) :: xdt, f1
    real(c_float), value :: xbase
    integer(c_int), intent(out) :: nharderrors
    real(c_float), intent(out) :: dmin, xsnr
    character(kind=c_char), intent(out) :: msg37(38)
    character(len=12) :: c1, c2
    character(len=4) :: g4
    character(len=37) :: m
    logical :: ln
    real :: d(180000), fx, ff, xb, dm, xs
    integer :: nh, i
    call c2f(call1, c1)
    call c2f(call2, c2)
    call c2f(grid4, g4)
    d = dd0
    ln = newdat /= 0
    fx = xdt
    ff = f1
    xb = xbase
    nh = -1
    dm = 0.
    xs = 0.
    m = repeat(' ', 37)
    call ft8_a7d(d, ln, c1, c2, g4, fx, ff, xb, nh, dm, m, xs)
    newdat = merge(1, 0, ln)
    xdt = fx
    f1 = ff
    nharderrors = nh
    dmin = dm
    xsnr = xs
    do i = 1, 37
       msg37(i) = m(i:i)
    end do
    msg37(38) = c_null_char
  end subroutine ft8w_a7d

  ! ft8_a8d (list decoding a nfqso).
  subroutine ft8w_a8d(dd, mycall, hiscall, hisgrid, f1a, xdt, fbest, xsnr, plog, msg37) &
       bind(C, name='ft8w_a8d')
    real(c_float), intent(in) :: dd(180000)
    character(kind=c_char), intent(in) :: mycall(*), hiscall(*), hisgrid(*)
    real(c_float), value :: f1a
    real(c_float), intent(out) :: xdt, fbest, xsnr, plog
    character(kind=c_char), intent(out) :: msg37(38)
    character(len=12) :: my12, his12
    character(len=6) :: g6
    character(len=37) :: m
    real :: d(180000), ff, fx, fb, xs, pl
    integer :: i
    call c2f(mycall, my12)
    call c2f(hiscall, his12)
    call c2f(hisgrid, g6)
    d = dd
    ff = f1a
    fx = 0.
    fb = 0.
    xs = 0.
    pl = 0.
    m = repeat(' ', 37)
    call ft8_a8d(d, my12, his12, g6, ff, fx, fb, xs, pl, m)
    xdt = fx
    fbest = fb
    xsnr = xs
    plog = pl
    do i = 1, 37
       msg37(i) = m(i:i)
    end do
    msg37(38) = c_null_char
  end subroutine ft8w_a8d

end module ft8_capi_test
