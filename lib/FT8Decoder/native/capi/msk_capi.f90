! msk_capi.f90 - API C di riferimento per MSK144 (WSJT-X 3.0.2), per le prove del port C#.
!
! La GUI decodifica MSK144 in tempo reale: a ogni blocco di 7*512 = 3584 campioni (k = 3584*n
! dall'inizio del periodo) chiama hspec, che dal secondo blocco passa gli ultimi 7168 campioni a
! mskrtd. mskw_period ripete questa sequenza su un periodo intero; mskw_rtd chiama mskrtd una volta.
! Training dell'equalizzatore disattivato (btrain = .false., coefficienti di fase nulli).
! GPLv3, come WSJT-X.

module msk_capi
  use, intrinsic :: iso_c_binding
  use packjt77
  implicit none
  private
  public :: mskw_rtd, mskw_period, mskw_reset, mskw_gen, mskw_bp128, mskw_bp40, mskw_enc128,  &
       mskw_enc40, mskw_analytic, mskw_spd144, mskw_sync144, mskw_frame144, mskw_spd40

  abstract interface
     subroutine msk_cb(user, line) bind(C)
       import :: c_ptr, c_char
       type(c_ptr), value :: user
       character(kind=c_char), dimension(*), intent(in) :: line
     end subroutine msk_cb
  end interface

  integer*2, allocatable, save :: d2(:)
  ! La GUI non imposta /patience/: four2a pianifica con FFTW_ESTIMATE (npatience = 0)
  integer :: npat_, nthr_
  common/patience/npat_, nthr_

contains

  subroutine tostr(src, n, dst)
    integer, intent(in) :: n
    character(kind=c_char), intent(in) :: src(n)
    character(len=*), intent(out) :: dst
    integer :: i
    dst = ' '
    do i = 1, min(n, len(dst))
       if (src(i) == c_null_char) exit
       dst(i:i) = src(i)
    end do
  end subroutine tostr

  subroutine fromstr(src, dst, n)
    character(len=*), intent(in) :: src
    integer, intent(in) :: n
    character(kind=c_char), intent(out) :: dst(n)
    integer :: i
    do i = 1, n
       dst(i) = ' '
       if (i <= len(src)) dst(i) = src(i:i)
    end do
  end subroutine fromstr

  ! Una chiamata di mskrtd sugli ultimi 7168 campioni. line(80): riga di WSJT-X, line(1)=char(0) se nulla.
  subroutine mskw_rtd(id2, nutc0, tsec, ntol, nrxfreq, ndepth, mycall, hiscall, bshmsg, bswl, line) &
       bind(C, name='mskw_rtd')
    integer(c_short), intent(in) :: id2(7168)
    integer(c_int), value :: nutc0, ntol, nrxfreq, ndepth, bshmsg, bswl
    real(c_float), value :: tsec
    character(kind=c_char), intent(in) :: mycall(12), hiscall(12)
    character(kind=c_char), intent(out) :: line(80)
    character*12 my, his
    character*80 ln
    logical*1 bsh, btr, bsw
    real*8 pc(5)
    integer*2 d(7168)
    npat_ = 0
    nthr_ = 1
    call tostr(mycall, 12, my)
    call tostr(hiscall, 12, his)
    bsh = bshmsg /= 0
    bsw = bswl /= 0
    btr = .false.
    pc = 0.d0
    d = id2
    ln = char(0)
    call mskrtd(d, nutc0, tsec, ntol, nrxfreq, ndepth, my, his, bsh, btr, pc, bsw, '.', ln)
    call fromstr(ln, line, 80)
  end subroutine mskw_rtd

  ! Un periodo come la GUI in tempo reale: hspec a k = 3584, 7168, ... <= npts, con d2 riempito fino a k-1
  ! (hspec passa a mskrtd id2(k-7167:k): l'ultimo campione non e' ancora arrivato ed e' 0).
  subroutine mskw_period(id2, npts, nutc0, ntrperiod, ntol, nrxfreq, ndepth, mycall, hiscall,     &
       bshmsg, bswl, cb, user) bind(C, name='mskw_period')
    integer(c_int), value :: npts, nutc0, ntrperiod, ntol, nrxfreq, ndepth, bshmsg, bswl
    integer(c_short), intent(in) :: id2(npts)
    character(kind=c_char), intent(in) :: mycall(12), hiscall(12)
    type(c_funptr), value :: cb
    type(c_ptr), value :: user
    procedure(msk_cb), pointer :: f
    character*12 my, his
    character*80 ln
    logical*1 bmsk, bsh, btr, bsw
    real*8 pc(5)
    real green(0:702), s(0:63,0:702), pxmax, dbng
    integer k, n, jh, ntrp, ingain
    character(kind=c_char) :: out(80)
    npat_ = 0
    nthr_ = 1
    call c_f_procpointer(cb, f)
    if (.not. allocated(d2)) allocate(d2(0:120*12000-1))
    n = min(npts, 120*12000)
    d2 = 0
    call tostr(mycall, 12, my)
    call tostr(hiscall, 12, his)
    bmsk = .true.
    bsh = bshmsg /= 0
    bsw = bswl /= 0
    btr = .false.
    pc = 0.d0
    ingain = 0
    ntrp = ntrperiod + 1000*iand(ndepth, 3)
    k = 3584
    do while (k <= n)
       ! come in tempo reale: al momento della chiamata sono arrivati solo i campioni 0..k-1
       d2(k-3584:k-1) = id2(k-3583:k)
       ln = char(0)
       call hspec(d2, k, nutc0, ntrp, nrxfreq, ntol, bmsk, btr, pc, ingain, my, his, bsh, bsw, '.', &
            green, s, jh, pxmax, dbng, ln)
       if (ln(1:1) /= char(0)) then
          call fromstr(ln, out, 80)
          call f(user, out)
       end if
       k = k + 3584
    end do
  end subroutine mskw_period

  ! Riporta mskrtd allo stato iniziale alla prossima chiamata (mskrtd si reinizializza quando cambiano
  ! i nominativi) e azzera le tabelle di packjt77. Non tocca nhasharray (usato solo con SWL).
  subroutine mskw_reset() bind(C, name='mskw_reset')
    integer*2 d(7168)
    character*12 a, b
    character*80 ln
    logical*1 f
    real*8 pc(5)
    npat_ = 0
    nthr_ = 1
    d = 0
    f = .false.
    pc = 0.d0
    a = '#R#'
    b = '#R#'
    call mskrtd(d, 0, 0.0, 100, 1500, 3, a, b, f, f, pc, f, '.', ln)
    call mskrtd(d, 0, 0.0, 100, 1500, 3, a, b, f, f, pc, f, '.', ln)
    a = ' '
    b = ' '
    call mskrtd(d, 0, 0.0, 100, 1500, 3, a, b, f, f, pc, f, '.', ln)
    calls10 = ''
    calls12 = ''
    calls22 = ''
    recent_calls = ''
    mycall13 = ''
    dxcall13 = ''
    ihash22 = -1
    nzhash = 0
  end subroutine mskw_reset

  subroutine mskw_gen(msg, ichk, msgsent, itone, itype) bind(C, name='mskw_gen')
    character(kind=c_char), intent(in) :: msg(37)
    integer(c_int), value :: ichk
    character(kind=c_char), intent(out) :: msgsent(37)
    integer(c_int), intent(out) :: itone(144), itype
    character*37 m, ms
    npat_ = 0
    nthr_ = 1
    call tostr(msg, 37, m)
    ms = ' '
    itone = 0
    call genmsk_128_90(m, ichk, ms, itone, itype)
    call fromstr(ms, msgsent, 37)
  end subroutine mskw_gen

  subroutine mskw_bp128(llr, maxit, msg77, cw, nharderror, iter) bind(C, name='mskw_bp128')
    real(c_float), intent(in) :: llr(128)
    integer(c_int), value :: maxit
    integer(c_int8_t), intent(out) :: msg77(77), cw(128)
    integer(c_int), intent(out) :: nharderror, iter
    integer*1 apmask(128), m(77), c(128)
    real l(128)
    npat_ = 0
    nthr_ = 1
    l = llr
    apmask = 0
    m = 0
    c = 0
    call bpdecode128_90(l, apmask, maxit, m, c, nharderror, iter)
    msg77 = m
    cw = c
  end subroutine mskw_bp128

  subroutine mskw_bp40(llr, maxit, decoded, niter) bind(C, name='mskw_bp40')
    real(c_float), intent(in) :: llr(32)
    integer(c_int), value :: maxit
    integer(c_int8_t), intent(out) :: decoded(16)
    integer(c_int), intent(out) :: niter
    integer*1 d(16)
    real l(32)
    npat_ = 0
    nthr_ = 1
    l = llr
    d = 0
    call bpdecode40(l, maxit, d, niter)
    decoded = d
  end subroutine mskw_bp40

  subroutine mskw_enc128(msg77, cw) bind(C, name='mskw_enc128')
    integer(c_int8_t), intent(in) :: msg77(77)
    integer(c_int8_t), intent(out) :: cw(128)
    integer*1 m(77), c(128)
    npat_ = 0
    nthr_ = 1
    m = msg77
    call encode_128_90(m, c)
    cw = c
  end subroutine mskw_enc128

  subroutine mskw_enc40(msg16, cw) bind(C, name='mskw_enc40')
    integer(c_int8_t), intent(in) :: msg16(16)
    integer(c_int8_t), intent(out) :: cw(32)
    integer*1 m(16), c(32)
    npat_ = 0
    nthr_ = 1
    m = msg16
    call encode_msk40(m, c)
    cw = c
  end subroutine mskw_enc40

  subroutine mskw_analytic(d, npts, nfft, c) bind(C, name='mskw_analytic')
    integer(c_int), value :: npts, nfft
    real(c_float), intent(in) :: d(npts)
    complex(c_float_complex), intent(out) :: c(nfft)
    real dd(npts)
    real*8 pc(5)
    logical*1 beq
    complex, save :: cbuf(8192)
    npat_ = 0
    nthr_ = 1
    dd = d
    pc = 0.d0
    beq = .true.
    call analytic(dd, npts, nfft, cbuf, pc, beq)
    c = cbuf(1:nfft)
  end subroutine mskw_analytic

  subroutine mskw_spd144(cbig, n, ntol, fc, nsuccess, msg, fret, tret, navg, ct, softbits)          &
       bind(C, name='mskw_spd144')
    integer(c_int), value :: n, ntol
    complex(c_float_complex), intent(in) :: cbig(n)
    real(c_float), value :: fc
    integer(c_int), intent(out) :: nsuccess, navg
    character(kind=c_char), intent(out) :: msg(37)
    real(c_float), intent(out) :: fret, tret, softbits(144)
    complex(c_float_complex), intent(out) :: ct(864)
    complex cb(n)
    character*37 m
    npat_ = 0
    nthr_ = 1
    cb = cbig
    fret = 0
    tret = 0
    navg = 0
    ct = 0
    softbits = 0
    call msk144spd(cb, n, ntol, nsuccess, m, fc, fret, tret, navg, ct, softbits)
    call fromstr(m, msg, 37)
  end subroutine mskw_spd144

  subroutine mskw_sync144(cdat, nframes, ntol, delf, navmask, npeaks, fc, fest, npklocs, nsuccess,  &
       xmax, c) bind(C, name='mskw_sync144')
    integer(c_int), value :: nframes, ntol, npeaks
    complex(c_float_complex), intent(in) :: cdat(864*nframes)
    real(c_float), value :: delf, fc
    integer(c_int), intent(in) :: navmask(nframes)
    real(c_float), intent(out) :: fest, xmax
    integer(c_int), intent(out) :: npklocs(npeaks), nsuccess
    complex(c_float_complex), intent(out) :: c(864)
    complex cd(864*nframes)
    integer nm(nframes)
    npat_ = 0
    nthr_ = 1
    cd = cdat
    nm = navmask
    call msk144sync(cd, nframes, ntol, delf, nm, npeaks, fc, fest, npklocs, nsuccess, xmax, c)
  end subroutine mskw_sync144

  subroutine mskw_frame144(c, softbits, msg, nsuccess) bind(C, name='mskw_frame144')
    complex(c_float_complex), intent(in) :: c(864)
    real(c_float), intent(out) :: softbits(144)
    character(kind=c_char), intent(out) :: msg(37)
    integer(c_int), intent(out) :: nsuccess
    complex cc(864)
    character*37 m
    npat_ = 0
    nthr_ = 1
    cc = c
    softbits = 0
    call msk144decodeframe(cc, softbits, m, nsuccess)
    call fromstr(m, msg, 37)
  end subroutine mskw_frame144

  subroutine mskw_spd40(cbig, n, ntol, mycall, hiscall, bswl, fc, nsuccess, msg, fret, tret, navg)   &
       bind(C, name='mskw_spd40')
    integer(c_int), value :: n, ntol, bswl
    complex(c_float_complex), intent(in) :: cbig(n)
    character(kind=c_char), intent(in) :: mycall(12), hiscall(12)
    real(c_float), value :: fc
    integer(c_int), intent(out) :: nsuccess, navg
    character(kind=c_char), intent(out) :: msg(37)
    real(c_float), intent(out) :: fret, tret
    complex cb(n)
    character*12 my, his
    character*37 m
    logical*1 bsw
    integer, save :: nhash(MAXRECENT,MAXRECENT) = -1
    npat_ = 0
    nthr_ = 1
    call tostr(mycall, 12, my)
    call tostr(hiscall, 12, his)
    bsw = bswl /= 0
    cb = cbig
    fret = 0
    tret = 0
    navg = 0
    call msk40spd(cb, n, ntol, my, his, bsw, nhash, nsuccess, m, fc, fret, tret, navg)
    call fromstr(m, msg, 37)
  end subroutine mskw_spd40

end module msk_capi
