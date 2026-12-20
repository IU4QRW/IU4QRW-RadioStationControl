! jt9_capi.f90 - C ABI per il decoder/encoder JT9 di WSJT-X 3.0.2 (GPLv3).
!
! jt9w_decode riproduce la GUI di WSJT-X: symspec chiamato ogni mezzo simbolo (k = 3456*n,
! n = 1..nhsym), poi lib/decoder.f90 (nmode 9) con nzhsym = nhsym, npts8 = nhsym*6912/16 e newdat.
! Gli altri export servono a verificare il port C# stadio per stadio.
!
! NOTA: symspec, downsam9, fchisq, interleave9, jt9fano usano variabili SAVE: non rientrante,
! un solo thread.

module jt9_capi
  use, intrinsic :: iso_c_binding
  use jt9_decode
  use packjt
  include 'jt9com.f90'
  private

  abstract interface
     subroutine jt9w_callback(user, sync, nsnr, dt, freq, ndrift, msg) bind(C)
       import :: c_ptr, c_int, c_float, c_char
       type(c_ptr), value :: user
       real(c_float), value :: sync
       integer(c_int), value :: nsnr
       real(c_float), value :: dt, freq
       integer(c_int), value :: ndrift
       character(kind=c_char), dimension(*), intent(in) :: msg
     end subroutine jt9w_callback
  end interface

  type, extends(jt9_decoder) :: capi9_decoder
  end type capi9_decoder

  type(capi9_decoder), save :: g9
  type(dec_data), target, save :: g9d
  procedure(jt9w_callback), pointer, save :: g9_cb => null()
  type(c_ptr), save :: g9_user

  integer :: npatience_, nthreads_
  common/patience/npatience_, nthreads_
  logical, save :: g9_fftw_init = .false.

  interface
     integer(c_int) function fftwf_init_threads_c() bind(C, name='fftwf_init_threads')
       import :: c_int
     end function fftwf_init_threads_c
  end interface

  public :: jt9w_symspec, jt9w_decode, jt9w_sync9, jt9w_softsym, jt9w_fano, jt9w_gen9, jt9w_interleave9

contains

  subroutine fft_setup()
    integer :: iret
    npatience_ = 1
    nthreads_ = 1
    if (.not. g9_fftw_init) then
       iret = fftwf_init_threads_c()
       g9_fftw_init = .true.
    end if
  end subroutine fft_setup

  ! symspec come la GUI: nhsym chiamate con k = 3456*n; id2 caricato tutto prima (ndiskdat).
  subroutine run_symspec(id2, npts, nhsym, lowsl)
    integer(c_short), intent(in) :: id2(*)
    integer, intent(in) :: npts, nhsym
    logical, intent(in) :: lowsl
    integer :: k, n, nsps, ingain, nminw, ihsym, npts8, npct
    real :: pxdb, df3, pxdbmax
    real :: s(NSMAX)
    logical*1 :: bls
    g9d%id2 = 0
    n = min(npts, NMAX)
    g9d%id2(1:n) = id2(1:n)
    g9d%params%ndiskdat = .true.
    g9d%ss = 0.
    g9d%savg = 0.
    nsps = 6912
    ingain = 0
    nminw = 1
    npct = 0
    bls = lowsl
    do n = 1, nhsym
       k = 3456*n
       call symspec(g9d, k, nsps, ingain, bls, nminw, pxdb, s, df3, ihsym, npts8, pxdbmax, npct)
    end do
  end subroutine run_symspec

  integer(c_int) function jt9w_symspec(id2, npts, nhsym, lowsl, ss, savg) bind(C, name='jt9w_symspec')
    integer(c_short), intent(in) :: id2(*)
    integer(c_int), value :: npts, nhsym, lowsl
    real(c_float), intent(out) :: ss(184, NSMAX), savg(NSMAX)
    call fft_setup()
    call run_symspec(id2, npts, nhsym, lowsl /= 0)
    ss = g9d%ss
    savg = g9d%savg
    jt9w_symspec = nhsym
  end function jt9w_symspec

  subroutine on_decoded(this, sync, snr, dt, freq, drift, decoded)
    class(jt9_decoder), intent(inout) :: this
    real, intent(in) :: sync
    integer, intent(in) :: snr
    real, intent(in) :: dt
    real, intent(in) :: freq
    integer, intent(in) :: drift
    character(len=22), intent(in) :: decoded
    character(kind=c_char) :: m(23)
    integer :: i
    do i = 1, 22
       m(i) = decoded(i:i)
    end do
    m(23) = c_null_char
    if (associated(g9_cb)) call g9_cb(g9_user, sync, snr, dt, freq, drift, m)
  end subroutine on_decoded

  ! Periodo completo: symspec per nhsym mezzi simboli, poi jt9_decode come decoder.f90.
  integer(c_int) function jt9w_decode(id2, npts, nhsym, lowsl, nfqso, nfa, nfsplit, nfb, ntol, nagain, &
       ndepth, nsubmode, cb, user) bind(C, name='jt9w_decode')
    integer(c_short), intent(in) :: id2(*)
    integer(c_int), value :: npts, nhsym, lowsl, nfqso, nfa, nfsplit, nfb, ntol, nagain, ndepth, nsubmode
    type(c_funptr), value :: cb
    type(c_ptr), value :: user
    logical :: newdat9
    integer :: npts8
    call fft_setup()
    call run_symspec(id2, npts, nhsym, lowsl /= 0)
    call c_f_procpointer(cb, g9_cb)
    g9_user = user
    newdat9 = .true.
    npts8 = (nhsym*6912)/16
    call g9%decode(on_decoded, g9d%ss, g9d%id2, nfqso, newdat9, npts8, nfa, nfsplit, nfb, ntol, nhsym, &
         nagain /= 0, ndepth, 9, nsubmode, 0)
    g9_cb => null()
    jt9w_decode = 0
  end function jt9w_decode

  subroutine jt9w_sync9(ss, nzhsym, lag1, lag2, ia, ib, ccfred, red2, ipk) bind(C, name='jt9w_sync9')
    real(c_float), intent(in) :: ss(184, NSMAX)
    integer(c_int), value :: nzhsym, lag1, lag2, ia, ib
    real(c_float), intent(out) :: ccfred(NSMAX), red2(NSMAX)
    integer(c_int), intent(out) :: ipk
    call sync9(ss, nzhsym, lag1, lag2, ia, ib, ccfred, red2, ipk)
  end subroutine jt9w_sync9

  ! softsym sull'audio gia' caricato da jt9w_symspec/jt9w_decode (g9d%id2).
  subroutine jt9w_softsym(npts8, newdat, fpk, syncpk, snrdb, xdt, freq, drift, a3, schk, soft) &
       bind(C, name='jt9w_softsym')
    integer(c_int), value :: npts8, newdat
    real(c_float), value :: fpk
    real(c_float), intent(out) :: syncpk, snrdb, xdt, freq, drift, a3, schk
    integer(c_int8_t), intent(out) :: soft(207)
    logical :: nd
    integer*1 :: i1(207)
    call fft_setup()
    nd = newdat /= 0
    call softsym(g9d%id2, npts8, 864, nd, fpk, syncpk, snrdb, xdt, freq, drift, a3, schk, i1)
    soft = i1
  end subroutine jt9w_softsym

  subroutine jt9w_fano(soft, limit, nlim, msg) bind(C, name='jt9w_fano')
    integer(c_int8_t), intent(in) :: soft(207)
    integer(c_int), value :: limit
    integer(c_int), intent(out) :: nlim
    character(kind=c_char), intent(out) :: msg(22)
    integer*1 :: i1(207)
    character*22 :: m
    integer :: i
    i1 = soft
    call jt9fano(i1, limit, nlim, m)
    do i = 1, 22
       msg(i) = m(i:i)
    end do
  end subroutine jt9w_fano

  subroutine jt9w_gen9(msg0, ichk, msgsent, itone, itype) bind(C, name='jt9w_gen9')
    character(kind=c_char), intent(in) :: msg0(22)
    integer(c_int), value :: ichk
    character(kind=c_char), intent(out) :: msgsent(22)
    integer(c_int), intent(out) :: itone(85), itype
    character*22 :: m, ms
    integer :: i
    do i = 1, 22
       m(i:i) = msg0(i)
    end do
    ms = ' '
    itone = 0
    call gen9(m, ichk, ms, itone, itype)
    do i = 1, 22
       msgsent(i) = ms(i:i)
    end do
  end subroutine jt9w_gen9

  subroutine jt9w_interleave9(ia, ndir, ib) bind(C, name='jt9w_interleave9')
    integer(c_int8_t), intent(in) :: ia(206)
    integer(c_int), value :: ndir
    integer(c_int8_t), intent(out) :: ib(206)
    integer*1 :: a(206), b(206)
    a = ia
    call interleave9(a, ndir, b)
    ib = b
  end subroutine jt9w_interleave9

end module jt9_capi
