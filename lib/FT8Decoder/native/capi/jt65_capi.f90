! jt65_capi.f90 - C ABI per il decoder/encoder JT65 di WSJT-X 3.0.2 (GPLv3).
!
! jt65w_decode riproduce la chiamata di lib/decoder.f90 (nmode 65): dd(1:52*12000)=id2 se newdat.
! Gli altri export servono a verificare il port C# stadio per stadio.
!
! NOTA: jt65_decode, decode65a, filbig, subtract65, extract... usano variabili SAVE e COMMON:
! non rientrante, un solo thread. CALL3.TXT (hint65) e avemsg.txt (avg65) stanno nella cartella
! scelta con jt65w_set_dir.

module jt65_capi
  use, intrinsic :: iso_c_binding
  use jt65_decode
  use jt65_mod
  use packjt
  use prog_args, only: data_dir, temp_dir
  implicit none
  private

  abstract interface
     subroutine jt65w_callback(user, sync, nsnr, dt, nfreq, ndrift, nflip, width, msg, nft, nqual, &
          nsmo, nsum, minsync) bind(C)
       import :: c_ptr, c_int, c_float, c_char
       type(c_ptr), value :: user
       real(c_float), value :: sync
       integer(c_int), value :: nsnr
       real(c_float), value :: dt
       integer(c_int), value :: nfreq, ndrift, nflip
       real(c_float), value :: width
       character(kind=c_char), dimension(*), intent(in) :: msg
       integer(c_int), value :: nft, nqual, nsmo, nsum, minsync
     end subroutine jt65w_callback
  end interface

  type, extends(jt65_decoder) :: capi65_decoder
  end type capi65_decoder

  type(capi65_decoder), save :: g65
  procedure(jt65w_callback), pointer, save :: g65_cb => null()
  type(c_ptr), save :: g65_user
  integer, save :: g65_count = 0
  real, save :: g65_dd(NZMAX)
  logical, save :: g65_newdat = .true.

  real :: ss_sync(552,NSZ)
  common/sync/ss_sync
  integer :: chansyms(63)
  common/chansyms65/chansyms
  real :: thresh0_
  common/steve/thresh0_
  integer :: npatience_, nthreads_
  common/patience/npatience_, nthreads_
  logical, save :: g65_fftw_init = .false.

  interface
     integer(c_int) function fftwf_init_threads_c() bind(C, name='fftwf_init_threads')
       import :: c_int
     end function fftwf_init_threads_c
  end interface

  public :: jt65w_set_dir, jt65w_decode, jt65w_gen65, jt65w_packmsg, jt65w_unpackmsg, jt65w_rs_encode, &
       jt65w_symspec, jt65w_sync65, jt65w_decode65a, jt65w_ftrsdap, jt65w_demod64a, jt65w_extract, &
       jt65w_subtract65, jt65w_param, jt65w_s3a

contains

  ! Come jt9: patience 1 (FFTW_ESTIMATE_PATIENT) e FFTW con i thread inizializzati (filbig chiama
  ! fftwf_plan_with_nthreads); 1 thread (WSJT-X ne usa fino a 3 per la FFT grande di filbig).
  subroutine fft_setup()
    integer(c_int) :: ir
    npatience_ = 1
    nthreads_ = 1
    if (.not. g65_fftw_init) then
       ir = fftwf_init_threads_c()
       g65_fftw_init = .true.
    end if
  end subroutine fft_setup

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

  subroutine jt65w_set_dir(dir) bind(C, name='jt65w_set_dir')
    character(kind=c_char), intent(in) :: dir(*)
    character(len=500) :: d
    call c2f(dir, d)
    data_dir = d
    temp_dir = d
  end subroutine jt65w_set_dir

  subroutine on_decode65(this, sync, snr, dt, freq, drift, nflip, width, decoded, ft, qual, nsmo, nsum, minsync)
    class(jt65_decoder), intent(inout) :: this
    real, intent(in) :: sync
    integer, intent(in) :: snr
    real, intent(in) :: dt
    integer, intent(in) :: freq
    integer, intent(in) :: drift
    integer, intent(in) :: nflip
    real, intent(in) :: width
    character(len=22), intent(in) :: decoded
    integer, intent(in) :: ft
    integer, intent(in) :: qual
    integer, intent(in) :: nsmo
    integer, intent(in) :: nsum
    integer, intent(in) :: minsync
    character(kind=c_char) :: buf(23)
    call f2c(decoded, buf)
    g65_count = g65_count + 1
    if (associated(g65_cb)) then
       call g65_cb(g65_user, real(sync, c_float), int(snr, c_int), real(dt, c_float), int(freq, c_int), &
            int(drift, c_int), int(nflip, c_int), real(width, c_float), buf, int(ft, c_int), int(qual, c_int), &
            int(nsmo, c_int), int(nsum, c_int), int(minsync, c_int))
    end if
  end subroutine on_decode65

  ! Decodifica un periodo JT65: npts campioni int16 @ 12000 Hz (il decoder usa 52*12000 campioni,
  ! il resto vale 0). newdat=0 riusa i dati del periodo precedente (nagain di WSJT-X).
  function jt65w_decode(iwave, npts, newdat, nutc, nf1, nf2, nfqso, ntol, nsubmode, minsync, nagain, &
       n2pass, nrobust, ntrials, naggressive, ndepth, emedelay, nclearave, mycall, hiscall, hisgrid, &
       nexp_decode, nqsoprogress, ljt65apon, cb, user) result(ndec) bind(C, name='jt65w_decode')
    integer(c_int16_t), intent(in) :: iwave(*)
    integer(c_int), value :: npts, newdat, nutc, nf1, nf2, nfqso, ntol, nsubmode, minsync, nagain, &
         n2pass, nrobust, ntrials, naggressive, ndepth, nclearave, nexp_decode, nqsoprogress, ljt65apon
    real(c_float), value :: emedelay
    character(kind=c_char), intent(in) :: mycall(*), hiscall(*), hisgrid(*)
    type(c_funptr), value :: cb
    type(c_ptr), value :: user
    integer(c_int) :: ndec
    character(len=12) :: mycall12, hiscall12
    character(len=6) :: hisgrid6
    integer, parameter :: npts65 = 52*12000
    integer :: n
    logical :: nd

    if (c_associated(cb)) then
       call c_f_procpointer(cb, g65_cb)
    else
       g65_cb => null()
    end if
    g65_user = user
    g65_count = 0
    call c2f(mycall, mycall12)
    call c2f(hiscall, hiscall12)
    call c2f(hisgrid, hisgrid6)
    if (newdat /= 0) then
       n = min(int(npts), npts65)
       g65_dd(1:n) = iwave(1:n)
       if (n < npts65) g65_dd(n+1:npts65) = 0.
    end if
    nd = newdat /= 0
    call fft_setup()
    open(14, file=trim(temp_dir)//'/avemsg.txt', status='unknown')
    call g65%decode(on_decode65, g65_dd, npts65, nd, int(nutc), int(nf1), int(nf2), int(nfqso), &
         int(ntol), int(nsubmode), int(minsync), nagain /= 0, int(n2pass), nrobust /= 0, int(ntrials), &
         int(naggressive), int(ndepth), real(emedelay), nclearave /= 0, mycall12, hiscall12, hisgrid6, &
         int(nexp_decode), int(nqsoprogress), ljt65apon /= 0)
    close(14)
    ndec = int(g65_count, c_int)
    g65_cb => null()
  end function jt65w_decode

  ! gen65: msg 22 char, itone(126), msgsent 23 byte (NUL finale), itype
  subroutine jt65w_gen65(msg, ichk, msgsent, itone, itype) bind(C, name='jt65w_gen65')
    character(kind=c_char), intent(in) :: msg(*)
    integer(c_int), value :: ichk
    character(kind=c_char), intent(out) :: msgsent(23)
    integer(c_int), intent(out) :: itone(126)
    integer(c_int), intent(out) :: itype
    interface
       subroutine gen65(msg00, ichk, msgsent0, itone, itype) bind(c)   ! lib/gen65.f90 e' BIND(c)
         character*1 msg00(23), msgsent0(23)
         integer ichk, itone(126), itype
       end subroutine gen65
    end interface
    character(len=22) :: m
    character(len=1) :: m1(23), ms1(23)
    integer :: it(126), ity, i
    call c2f(msg, m)
    do i = 1, 22
       m1(i) = m(i:i)
    end do
    m1(23) = char(0)
    it = 0
    ity = 0
    call gen65(m1, int(ichk), ms1, it, ity)
    do i = 1, 23
       msgsent(i) = ms1(i)
    end do
    itone = it
    itype = ity
  end subroutine jt65w_gen65

  subroutine jt65w_packmsg(msg, dat, itype) bind(C, name='jt65w_packmsg')
    character(kind=c_char), intent(in) :: msg(*)
    integer(c_int), intent(out) :: dat(12)
    integer(c_int), intent(out) :: itype
    character(len=22) :: m
    integer :: d(12), it
    call c2f(msg, m)
    d = 0
    it = 0
    call packmsg(m, d, it)
    dat = d
    itype = it
  end subroutine jt65w_packmsg

  subroutine jt65w_unpackmsg(dat, msg) bind(C, name='jt65w_unpackmsg')
    integer(c_int), intent(in) :: dat(12)
    character(kind=c_char), intent(out) :: msg(23)
    character(len=22) :: m
    integer :: d(12)
    d = dat
    call unpackmsg(d, m)
    call f2c(m, msg)
  end subroutine jt65w_unpackmsg

  subroutine jt65w_rs_encode(dgen, sent) bind(C, name='jt65w_rs_encode')
    integer(c_int), intent(in) :: dgen(12)
    integer(c_int), intent(out) :: sent(63)
    integer :: d(12), s(63)
    d = dgen
    s = 0
    call rs_encode(d, s)
    sent = s
  end subroutine jt65w_rs_encode

  ! symspec65 + flat65: dd(npts) reale; ss(552,3413) (common/sync), savg(3413), ref(3413)
  subroutine jt65w_symspec(dd, npts, nqsym, savg, ss) bind(C, name='jt65w_symspec')
    integer(c_int), value :: npts
    real(c_float), intent(in) :: dd(npts)
    integer(c_int), intent(out) :: nqsym
    real(c_float), intent(out) :: savg(NSZ), ss(552,NSZ)
    real :: d(npts), sv(NSZ)
    integer :: nq
    d = dd
    call fft_setup()
    ss_sync = 0.
    call symspec65(d, int(npts), nq, sv)
    nqsym = nq
    savg = sv
    ss = ss_sync
  end subroutine jt65w_symspec

  ! sync65 sullo spettro lasciato da jt65w_symspec; ca(4,300): freq, dt, sync, flip
  subroutine jt65w_sync65(nfa, nfb, ntol, nqsym, nrobust, bvhf, thresh, ncand, ca) bind(C, name='jt65w_sync65')
    integer(c_int), value :: nfa, nfb, ntol, nqsym, nrobust, bvhf
    real(c_float), value :: thresh
    integer(c_int), intent(out) :: ncand
    real(c_float), intent(out) :: ca(4,300)
    type candidate
       real freq
       real dt
       real sync
       real flip
    end type candidate
    type(candidate) c(300)
    integer :: nc, i
    thresh0_ = thresh
    nc = 0
    c(:)%freq = 0.; c(:)%dt = 0.; c(:)%sync = 0.; c(:)%flip = 0.
    call sync65(int(nfa), int(nfb), int(ntol), int(nqsym), c, nc, int(nrobust), bvhf /= 0)
    ncand = nc
    do i = 1, 300
       ca(1,i) = c(i)%freq
       ca(2,i) = c(i)%dt
       ca(3,i) = c(i)%sync
       ca(4,i) = c(i)%flip
    end do
  end subroutine jt65w_sync65

  ! decode65a su dd(720000) (dopo jt65w_symspec per ref/dfref). a(5), s1 nel modulo.
  subroutine jt65w_decode65a(dd, npts, newdat, f0, nflip, mode65, ntrials, naggressive, ndepth, ntol, &
       sync2, a, dt, nft, nspecial, qual, nhist, nsmo, decoded) bind(C, name='jt65w_decode65a')
    real(c_float), intent(in) :: dd(NZMAX)
    integer(c_int), value :: npts, newdat, mode65, ntrials, naggressive, ndepth, ntol
    real(c_float), value :: f0
    integer(c_int), intent(inout) :: nflip
    real(c_float), intent(out) :: sync2, a(5), qual
    real(c_float), intent(inout) :: dt
    integer(c_int), intent(out) :: nft, nspecial, nhist, nsmo
    character(kind=c_char), intent(out) :: decoded(23)
    real, save :: d(NZMAX)
    logical :: nd
    integer :: nqd, nf, nfl, nsp, nh, ns
    real :: s2, aa(5), dtx, q, f
    character(len=22) :: dec
    character(len=12) :: c12
    character(len=6) :: g6
    d = dd
    nd = newdat /= 0
    call fft_setup()
    nqd = 0
    nfl = nflip
    f = f0
    dtx = dt
    nf = 0
    nsp = 0
    q = 0.
    nh = 0
    ns = 0
    aa = 0.
    s2 = 0.
    c12 = ' '
    g6 = ' '
    dec = ' '
    call decode65a(d, int(npts), nd, nqd, f, nfl, int(mode65), int(ntrials), int(naggressive), &
         int(ndepth), int(ntol), c12, c12, g6, 0, .false., .false., s2, aa, dtx, nf, nsp, q, nh, ns, dec)
    nflip = nfl
    sync2 = s2
    a = aa
    dt = dtx
    nft = nf
    nspecial = nsp
    qual = q
    nhist = nh
    nsmo = ns
    call f2c(dec, decoded)
  end subroutine jt65w_decode65a

  subroutine jt65w_ftrsdap(mrsym, mrprob, mr2sym, mr2prob, ap, ntrials, correct, param_out, ntry) &
       bind(C, name='jt65w_ftrsdap')
    integer(c_int), intent(in) :: mrsym(63), mrprob(63), mr2sym(63), mr2prob(63), ap(12)
    integer(c_int), value :: ntrials
    integer(c_int), intent(out) :: correct(63), param_out(0:9), ntry
    integer :: a1(63), a2(63), a3(63), a4(63), a5(12), c(63), nt, nn
    a1 = mrsym; a2 = mrprob; a3 = mr2sym; a4 = mr2prob; a5 = ap
    c = 0
    nt = ntrials
    nn = 0
    param = 0
    call ftrsdap(a1, a2, a3, a4, a5, nt, c, param, nn)
    correct = c
    param_out = param
    ntry = nn
  end subroutine jt65w_ftrsdap

  subroutine jt65w_demod64a(s3, nadd, afac1, mrsym, mrprob, mr2sym, mr2prob, ntest, nlow) &
       bind(C, name='jt65w_demod64a')
    real(c_float), intent(in) :: s3(64,63)
    integer(c_int), value :: nadd
    real(c_float), value :: afac1
    integer(c_int), intent(out) :: mrsym(63), mrprob(63), mr2sym(63), mr2prob(63), ntest, nlow
    real :: s(64,63)
    integer :: a1(63), a2(63), a3(63), a4(63), nt, nl
    s = s3
    call demod64a(s, int(nadd), real(afac1), a1, a2, a3, a4, nt, nl)
    mrsym = a1; mrprob = a2; mr2sym = a3; mr2prob = a4; ntest = nt; nlow = nl
  end subroutine jt65w_demod64a

  subroutine jt65w_extract(s3, nadd, mode65, ntrials, naggressive, ndepth, nflip, ncount, nhist, decoded, &
       ltext, nft, qual) bind(C, name='jt65w_extract')
    real(c_float), intent(in) :: s3(64,63)
    integer(c_int), value :: nadd, mode65, ntrials, naggressive, ndepth, nflip
    integer(c_int), intent(out) :: ncount, nhist, ltext, nft
    real(c_float), intent(out) :: qual
    character(kind=c_char), intent(out) :: decoded(23)
    real :: s(64,63), q
    integer :: nc, nh, nf
    logical :: lt
    character(len=22) :: dec
    character(len=12) :: c12
    character(len=6) :: g6
    s = s3
    c12 = ' '
    g6 = ' '
    nc = 0; nh = 0; nf = 0; q = 0.; lt = .false.
    call extract(s, int(nadd), int(mode65), int(ntrials), int(naggressive), int(ndepth), int(nflip), c12, c12, &
         g6, 0, .false., nc, nh, dec, lt, nf, q)
    ncount = nc; nhist = nh; nft = nf; qual = q
    ltext = merge(1, 0, lt)
    call f2c(dec, decoded)
  end subroutine jt65w_extract

  ! subtract65 con correct(63) (common/chansyms65) dato: dd(720000) in/out
  subroutine jt65w_subtract65(dd, npts, f0, dt, correct) bind(C, name='jt65w_subtract65')
    real(c_float), intent(inout) :: dd(NZMAX)
    integer(c_int), value :: npts
    real(c_float), value :: f0, dt
    integer(c_int), intent(in) :: correct(63)
    real, save :: d(NZMAX)
    d = dd
    call fft_setup()
    chansyms = correct
    call subtract65(d, int(npts), real(f0), real(dt))
    dd = d
  end subroutine jt65w_subtract65

  subroutine jt65w_param(p, s1out, correct) bind(C, name='jt65w_param')
    integer(c_int), intent(out) :: p(0:9)
    real(c_float), intent(out) :: s1out(512,126)
    integer(c_int), intent(out) :: correct(63)
    p = param
    s1out = s1
    correct = chansyms
  end subroutine jt65w_param

  subroutine jt65w_s3a(s3out) bind(C, name='jt65w_s3a')
    real(c_float), intent(out) :: s3out(64,63)
    s3out = s3a
  end subroutine jt65w_s3a

end module jt65_capi
