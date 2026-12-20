! q65_capi.f90 - C ABI per il decoder/encoder Q65 di WSJT-X 3.0.2 (GPLv3).
!
! q65w_decode riproduce la chiamata di lib/decoder.f90 per Q65 (nmode 66, nqd=1). Gli altri
! export servono a verificare il port C# stadio per stadio.
!
! NOTA: le routine WSJT-X usano variabili SAVE e di modulo (spettri mediati s1a, storico
! q65_hist): non rientranti, un solo thread. q65_write_red scrive sull'unita' 17 e decode
! accoda righe a data_dir/q65_decodes.txt: q65w_set_dir sceglie la cartella (temporanea).

module q65_capi
  use, intrinsic :: iso_c_binding
  use q65_decode, only: q65_decoder
  use q65, only: q65_symspec, q65_clravg, nsps, istep, nsmo, mode_q65, lnewdat, NSTEP, ncand, &
       candidates, navg, iseq
  use prog_args, only: data_dir, temp_dir
  implicit none
  private

  integer, parameter :: NMAXQ = 300*12000

  abstract interface
     subroutine q65w_callback(user, nutc, snr1, nsnr, dt, freq, idec, nused, msg) bind(C)
       import :: c_ptr, c_int, c_float, c_char
       type(c_ptr), value :: user
       integer(c_int), value :: nutc
       real(c_float), value :: snr1
       integer(c_int), value :: nsnr
       real(c_float), value :: dt
       real(c_float), value :: freq
       integer(c_int), value :: idec
       integer(c_int), value :: nused
       character(kind=c_char), dimension(*), intent(in) :: msg
     end subroutine q65w_callback
  end interface

  type, extends(q65_decoder) :: capiq_decoder
  end type capiq_decoder

  type(capiq_decoder), save :: gq
  procedure(q65w_callback), pointer, save :: gq_cb => null()
  type(c_ptr), save :: gq_user
  integer, save :: gq_count = 0
  integer*2, save :: gq_wave(NMAXQ)

  public :: q65w_set_dir, q65w_decode, q65w_genq65, q65w_genwave, q65w_enc, q65w_intrinsics, &
       q65w_dec, q65w_dec_fullaplist, q65w_set_list, q65w_ap, q65w_ana64, q65w_spec64, &
       q65w_twkfreq, q65w_symspec, q65w_candidates, q65w_navg, q65w_clravg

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

  subroutine ensure_init()
    integer :: dgen(13), cw(63)
    logical, save :: done = .false.
    if (done) return
    dgen = 0
    call q65_enc(dgen, cw)          ! inizializza il codec C (static first)
    done = .true.
  end subroutine ensure_init

  ! Cartella per red.dat (unita' 17) e q65_decodes.txt
  subroutine q65w_set_dir(dir) bind(C, name='q65w_set_dir')
    character(kind=c_char), intent(in) :: dir(*)
    character(len=500) :: d
    logical :: op
    call c2f(dir, d)
    data_dir = d
    temp_dir = d
    inquire(unit=17, opened=op)
    if (op) close(17)
    open(17, file=trim(temp_dir)//'/red.dat', status='unknown')
  end subroutine q65w_set_dir

  subroutine on_decodeq(this, nutc, snr1, nsnr, dt, freq, decoded, idec, nused, ntrperiod)
    class(q65_decoder), intent(inout) :: this
    integer, intent(in) :: nutc
    real, intent(in) :: snr1
    integer, intent(in) :: nsnr
    real, intent(in) :: dt
    real, intent(in) :: freq
    character(len=37), intent(in) :: decoded
    integer, intent(in) :: idec
    integer, intent(in) :: nused
    integer, intent(in) :: ntrperiod
    character(kind=c_char) :: buf(38)
    call f2c(decoded, buf)
    gq_count = gq_count + 1
    if (associated(gq_cb)) then
       call gq_cb(gq_user, int(nutc, c_int), real(snr1, c_float), int(nsnr, c_int), real(dt, c_float), &
            real(freq, c_float), int(idec, c_int), int(nused, c_int), buf)
    end if
  end subroutine on_decodeq

  ! Decodifica un periodo Q65 (ntrperiod*12000 campioni int16 @ 12000 Hz).
  ! lclearave: in/out (il decoder lo azzera). navg0 = 1000*navg(0)+navg(1). nqf(20) solo NA VHF.
  function q65w_decode(iwave, nutc, ntrperiod, nsubmode, nfqso, ntol, ndepth, nfa, nfb, lclearave, &
       single_decode, lagain, max_drift0, lnewdat0, emedelay, mycall, hiscall, hisgrid, nqsoprog, &
       ncontest, lapcqonly, navg0, nqf, cb, user) result(ndec) bind(C, name='q65w_decode')
    integer(c_int16_t), intent(in) :: iwave(*)
    integer(c_int), value :: nutc, ntrperiod, nsubmode, nfqso, ntol, ndepth, nfa, nfb
    integer(c_int), intent(inout) :: lclearave
    integer(c_int), value :: single_decode, lagain, max_drift0, lnewdat0, nqsoprog, ncontest, lapcqonly
    real(c_float), value :: emedelay
    character(kind=c_char), intent(in) :: mycall(*), hiscall(*), hisgrid(*)
    integer(c_int), intent(out) :: navg0
    integer(c_int), intent(out) :: nqf(20)
    type(c_funptr), value :: cb
    type(c_ptr), value :: user
    integer(c_int) :: ndec
    character(len=12) :: mycall12, hiscall12
    character(len=6) :: hisgrid6
    logical :: lclr
    integer :: npts, nav, nq(20)
    logical :: op

    inquire(unit=17, opened=op)
    if (.not. op) open(17, file=trim(temp_dir)//'/red.dat', status='unknown')
    if (c_associated(cb)) then
       call c_f_procpointer(cb, gq_cb)
    else
       gq_cb => null()
    end if
    gq_user = user
    gq_count = 0
    call c2f(mycall, mycall12)
    call c2f(hiscall, hiscall12)
    call c2f(hisgrid, hisgrid6)
    npts = ntrperiod*12000
    gq_wave(1:npts) = iwave(1:npts)
    if (npts < NMAXQ) gq_wave(npts+1:) = 0
    lclr = lclearave /= 0
    nav = 0
    nq = 0
    call gq%decode(on_decodeq, gq_wave, 1, int(nutc), int(ntrperiod), int(nsubmode), int(nfqso), &
         int(ntol), int(ndepth), int(nfa), int(nfb), lclr, single_decode /= 0, lagain /= 0, &
         int(max_drift0), lnewdat0 /= 0, real(emedelay), mycall12, hiscall12, hisgrid6, int(nqsoprog), &
         int(ncontest), lapcqonly /= 0, nav, nq)
    lclearave = merge(1, 0, lclr)
    navg0 = nav
    nqf = nq
    ndec = int(gq_count, c_int)
    gq_cb => null()
  end function q65w_decode

  ! genq65: itone(85), msgsent 38 byte
  subroutine q65w_genq65(msg, msgsent, itone, i3, n3) bind(C, name='q65w_genq65')
    character(kind=c_char), intent(in) :: msg(*)
    character(kind=c_char), intent(out) :: msgsent(38)
    integer(c_int), intent(out) :: itone(85), i3, n3
    character(len=37) :: m, ms
    integer :: it(85), j3, k3
    call ensure_init()
    call c2f(msg, m)
    it = 0
    ms = ' '
    call genq65(m, 0, ms, it, j3, k3)
    call f2c(ms, msgsent)
    itone = it
    i3 = j3
    n3 = k3
  end subroutine q65w_genq65

  ! genwave (fase continua, reale)
  subroutine q65w_genwave(itone, nsym, nsps, nwave, fsample, tonespacing, f0, wave) &
       bind(C, name='q65w_genwave')
    integer(c_int), intent(in) :: itone(*)
    integer(c_int), value :: nsym, nsps, nwave
    real(c_float), value :: fsample, f0
    real(c_double), value :: tonespacing
    real(c_float), intent(out) :: wave(nwave)
    complex :: cdummy(1)
    integer :: it(nsym)
    it = itone(1:nsym)
    call genwave(it, int(nsym), int(nsps), int(nwave), real(fsample), real(tonespacing, 8), &
         real(f0), 0, cdummy, wave)
  end subroutine q65w_genwave

  subroutine q65w_enc(dgen, codeword) bind(C, name='q65w_enc')
    integer(c_int), intent(in) :: dgen(13)
    integer(c_int), intent(out) :: codeword(63)
    integer :: d(13), cw(63)
    call ensure_init()
    d = dgen
    call q65_enc(d, cw)
    codeword = cw
  end subroutine q65w_enc

  ! s3(LL*63) con LL = 64*(2+2**submode); s3prob(64*63)
  subroutine q65w_intrinsics(s3, submode, b90ts, fading, s3prob) bind(C, name='q65w_intrinsics')
    real(c_float), intent(in) :: s3(*)
    integer(c_int), value :: submode, fading
    real(c_float), value :: b90ts
    real(c_float), intent(out) :: s3prob(64*63)
    integer :: ns, nf
    real :: b
    call ensure_init()
    ns = submode
    nf = fading
    b = b90ts
    call q65_intrinsics_ff(s3, ns, b, nf, s3prob)
  end subroutine q65w_intrinsics

  subroutine q65w_dec(s3, s3prob, apmask, apsymbols, maxiters, esnodb, xdec, irc) bind(C, name='q65w_dec')
    real(c_float), intent(in) :: s3(*), s3prob(64*63)
    integer(c_int), intent(in) :: apmask(13), apsymbols(13)
    integer(c_int), value :: maxiters
    real(c_float), intent(out) :: esnodb
    integer(c_int), intent(out) :: xdec(13), irc
    integer :: am(13), as(13), mi, xd(13), rc
    real :: e
    call ensure_init()
    am = apmask
    as = apsymbols
    mi = maxiters
    xd = 0
    call q65_dec(s3, s3prob, am, as, mi, e, xd, rc)
    esnodb = e
    xdec = xd
    irc = rc
  end subroutine q65w_dec

  subroutine q65w_dec_fullaplist(s3, s3prob, codewords, ncw, esnodb, xdec, plog, irc) &
       bind(C, name='q65w_dec_fullaplist')
    real(c_float), intent(in) :: s3(*), s3prob(64*63)
    integer(c_int), intent(in) :: codewords(63, *)
    integer(c_int), value :: ncw
    real(c_float), intent(out) :: esnodb, plog
    integer(c_int), intent(out) :: xdec(13), irc
    integer :: n, xd(13), rc
    real :: e, p
    call ensure_init()
    n = ncw
    xd = 0
    call q65_dec_fullaplist(s3, s3prob, codewords, n, e, xd, p, rc)
    esnodb = e
    xdec = xd
    plog = p
    irc = rc
  end subroutine q65w_dec_fullaplist

  subroutine q65w_set_list(mycall, hiscall, hisgrid, codewords, ncw) bind(C, name='q65w_set_list')
    character(kind=c_char), intent(in) :: mycall(*), hiscall(*), hisgrid(*)
    integer(c_int), intent(out) :: codewords(63, 206), ncw
    character(len=12) :: m, h
    character(len=6) :: g
    integer :: cw(63, 206), n
    call ensure_init()
    call c2f(mycall, m)
    call c2f(hiscall, h)
    call c2f(hisgrid, g)
    cw = 0
    n = 0
    call q65_set_list(m, h, g, cw, n)
    codewords = cw
    ncw = n
  end subroutine q65w_set_list

  ! q65_ap + conversione 78 bit -> 13 simboli a 6 bit (come in q65_decode.f90).
  ! apsym0(58) deve gia' avere i -1 sostituiti con 0.
  subroutine q65w_ap(nqsoprog, ipass, ncontest, lapcqonly, apsym0in, iaptype, apmask, apsymbols) &
       bind(C, name='q65w_ap')
    integer(c_int), value :: nqsoprog, ipass, ncontest, lapcqonly
    integer(c_int), intent(in) :: apsym0in(58)
    integer(c_int), intent(out) :: iaptype, apmask(13), apsymbols(13)
    integer :: a0(58), m1(78), s1(78), it, am(13), as(13)
    character*78 c78
    logical :: lcq
    a0 = apsym0in
    m1 = 0
    s1 = 0
    lcq = lapcqonly /= 0
    call q65_ap(int(nqsoprog), int(ipass), int(ncontest), lcq, it, a0, m1, s1)
    write(c78,'(78i1)') m1
    read(c78,'(13b6.6)') am
    write(c78,'(78i1)') s1
    read(c78,'(13b6.6)') as
    iaptype = it
    apmask = am
    apsymbols = as
  end subroutine q65w_ap

  subroutine q65w_ana64(iwave, npts, c0) bind(C, name='q65w_ana64')
    integer(c_int16_t), intent(in) :: iwave(*)
    integer(c_int), value :: npts
    complex(c_float_complex), intent(out) :: c0(0:npts-1)
    integer*2, allocatable :: w(:)
    allocate(w(npts))
    w = iwave(1:npts)
    call ana64(w, int(npts), c0)
  end subroutine q65w_ana64

  subroutine q65w_spec64(c0, npts, nsps, mode_q65_, jpk, s3, LL) bind(C, name='q65w_spec64')
    integer(c_int), value :: npts, nsps, mode_q65_, jpk, LL
    complex(c_float_complex), intent(in) :: c0(0:npts-1)
    real(c_float), intent(out) :: s3(LL, 63)
    call spec64(c0, int(npts), int(nsps), int(mode_q65_), int(jpk), s3, int(LL), 63)
  end subroutine q65w_spec64

  subroutine q65w_twkfreq(c3, c4, npts, fsample, a) bind(C, name='q65w_twkfreq')
    integer(c_int), value :: npts
    complex(c_float_complex), intent(in) :: c3(npts)
    complex(c_float_complex), intent(out) :: c4(npts)
    real(c_float), value :: fsample
    real(c_float), intent(in) :: a(3)
    real :: aa(3)
    aa = a
    call twkfreq(c3, c4, int(npts), real(fsample), aa)
  end subroutine q65w_twkfreq

  ! Spettri di simbolo (q65_symspec) senza aggiornare la media; restituisce iz, jz.
  subroutine q65w_symspec(iwave, ntrperiod, nsubmode, s1out, maxsize, izout, jzout) &
       bind(C, name='q65w_symspec')
    integer(c_int16_t), intent(in) :: iwave(*)
    integer(c_int), value :: ntrperiod, nsubmode, maxsize
    real(c_float), intent(out) :: s1out(maxsize)
    integer(c_int), intent(out) :: izout, jzout
    integer*2, allocatable :: w(:)
    real, allocatable :: s(:,:)
    integer :: iz, jz, ns
    real :: txt, dff
    logical :: save_new
    ns = 1800
    if (ntrperiod == 30) ns = 3600
    if (ntrperiod == 60) ns = 7200
    if (ntrperiod == 120) ns = 16000
    if (ntrperiod == 300) ns = 41472
    nsps = ns
    mode_q65 = 2**nsubmode
    dff = 12000.0/nsps
    istep = nsps/NSTEP
    iz = 5000.0/dff
    txt = 85.0*nsps/12000.0
    jz = (txt+1.0)*12000.0/istep
    if (nsps >= 6912) jz = (txt+2.0)*12000.0/istep
    nsmo = int(0.5*mode_q65*mode_q65)
    if (nsmo < 1) nsmo = 1
    izout = iz
    jzout = jz
    if (iz*jz > maxsize) return
    allocate(w(ntrperiod*12000), s(iz, jz))
    w = iwave(1:ntrperiod*12000)
    s = 0.
    save_new = lnewdat
    lnewdat = .false.
    call q65_symspec(w, ntrperiod*12000, iz, jz, s)
    lnewdat = save_new
    s1out(1:iz*jz) = reshape(s, [iz*jz])
  end subroutine q65w_symspec

  ! Candidati dell'ultima q65_ccf_22 (variabili di modulo)
  subroutine q65w_candidates(ncandout, cand) bind(C, name='q65w_candidates')
    integer(c_int), intent(out) :: ncandout
    real(c_float), intent(out) :: cand(20, 3)
    ncandout = ncand
    cand = candidates
  end subroutine q65w_candidates

  subroutine q65w_navg(n) bind(C, name='q65w_navg')
    integer(c_int), intent(out) :: n(0:1)
    n = navg
  end subroutine q65w_navg

  subroutine q65w_clravg(iseq_) bind(C, name='q65w_clravg')
    integer(c_int), value :: iseq_
    iseq = iseq_
    call q65_clravg
  end subroutine q65w_clravg

end module q65_capi
