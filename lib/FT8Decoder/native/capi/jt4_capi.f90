! jt4_capi.f90 - C ABI per il decoder/encoder JT4 di WSJT-X 3.0.2 (GPLv3).
!
! jt4w_decode riproduce lib/decoder.f90 (nmode 4) come in jt9.exe: jz = 52*12000 campioni di id2
! (zeri oltre quelli passati), wav11 (12000 -> 11025 Hz), poi jt4_decoder%decode (lpf1, wsjt4).
! Le righe sono quelle di decoder.f90 (jt4_decoded e jt4_average). Gli altri export servono a
! verificare il port C# stadio per stadio.
!
! NOTA: wsjt4, avg4, deep4, lpf1, wav11, extract4 usano variabili SAVE e i dati del modulo jt4:
! non rientrante, un solo thread. deep4 scrive sull'unita' 77: qui e' aperta su NUL.

module jt4_capi
  use, intrinsic :: iso_c_binding
  use jt4_decode
  use jt4
  use packjt
  use prog_args, only: data_dir
  private

  abstract interface
     subroutine jt4w_callback(user, kind, line, snr, dt, freq, qual, ich, ave) bind(C)
       import :: c_ptr, c_int, c_float, c_char
       type(c_ptr), value :: user
       integer(c_int), value :: kind
       character(kind=c_char), dimension(*), intent(in) :: line
       integer(c_int), value :: snr
       real(c_float), value :: dt
       integer(c_int), value :: freq
       real(c_float), value :: qual
       integer(c_int), value :: ich, ave
     end subroutine jt4w_callback
  end interface

  type, extends(jt4_decoder) :: capi4_decoder
  end type capi4_decoder

  type(capi4_decoder), save :: gj4
  procedure(jt4w_callback), pointer, save :: j4_cb => null()
  type(c_ptr), save :: j4_user
  integer, save :: j4_nutc
  logical, save :: j4_u77 = .false.

  integer, parameter :: NZ12 = 60*12000
  integer(c_short), save :: j4_id2(NZ12)
  real, save :: j4_dd(NZ12)

  integer :: npatience_, nthreads_
  common/patience/npatience_, nthreads_
  logical, save :: j4_fftw_init = .false.

  interface
     integer(c_int) function fftwf_init_threads_c() bind(C, name='fftwf_init_threads')
       import :: c_int
     end function fftwf_init_threads_c
  end interface

  public :: jt4w_decode, jt4w_gen4, jt4w_encode4, jt4w_extract4, jt4w_wav11, jt4w_lpf1, jt4w_sync4, &
       jt4w_decode4, jt4w_getsnr, jt4w_deep4

contains

  subroutine setup()
    integer :: iret
    npatience_ = 1          ! come jt9.exe
    nthreads_ = 1
    if (.not. j4_fftw_init) then
       iret = fftwf_init_threads_c()
       j4_fftw_init = .true.
    end if
    if (.not. j4_u77) then
       open(77, file='NUL', status='unknown')
       j4_u77 = .true.
    end if
  end subroutine setup

  subroutine set_datadir(dir)
    character(kind=c_char), intent(in) :: dir(*)
    integer :: i
    data_dir = ' '
    do i = 1, 500
       if (dir(i) == c_null_char) exit
       data_dir(i:i) = dir(i)
    end do
  end subroutine set_datadir

  subroutine emit(kind, line, snr, dt, freq, qual, ich, ave)
    integer, intent(in) :: kind, snr, freq, ich, ave
    character(len=*), intent(in) :: line
    real, intent(in) :: dt, qual
    character(kind=c_char) :: m(81)
    integer :: i, n
    n = min(len(line), 80)
    m = c_null_char
    do i = 1, n
       m(i) = line(i:i)
    end do
    if (associated(j4_cb)) call j4_cb(j4_user, kind, m, snr, dt, freq, qual, ich, ave)
  end subroutine emit

  ! jt4_decoded di decoder.f90
  subroutine on_decoded(this, snr, dt, freq, have_sync, sync, is_deep, decoded0, qual, ich, is_average, ave)
    class(jt4_decoder), intent(inout) :: this
    integer, intent(in) :: snr
    real, intent(in) :: dt
    integer, intent(in) :: freq
    logical, intent(in) :: have_sync
    logical, intent(in) :: is_deep
    character(len=1), intent(in) :: sync
    character(len=22), intent(in) :: decoded0
    real, intent(in) :: qual
    integer, intent(in) :: ich
    logical, intent(in) :: is_average
    integer, intent(in) :: ave
    character*22 decoded
    character*3 cflags
    character*80 line
    line = ' '
    if (have_sync) then
       decoded = decoded0
       cflags = '   '
       if (decoded .ne. '                      ') then
          cflags = 'f  '
          if (is_deep) then
             cflags = 'd  '
             write(cflags(2:2), '(i1)') min(int(qual), 9)
             if (qual .ge. 10.0) cflags(2:2) = '*'
             if (qual .lt. 3.0) decoded(22:22) = '?'
          endif
          if (is_average) then
             write(cflags(3:3), '(i1)') min(ave, 9)
             if (ave .ge. 10) cflags(3:3) = '*'
             if (cflags(1:1) .eq. 'f') cflags = cflags(1:1)//cflags(3:3)//' '
          endif
       endif
       write(line, 1000) j4_nutc, snr, dt, freq, sync, decoded, cflags
1000   format(i4.4,i4,f5.1,i5,1x,'$',a1,1x,a22,1x,a3)
    else
       write(line, 1000) j4_nutc, snr, dt, freq
    end if
    call emit(0, line, snr, dt, freq, qual, ich, ave)
  end subroutine on_decoded

  ! jt4_average di decoder.f90 (riga di avemsg.txt)
  subroutine on_average(this, used, utc, sync, dt, freq, flip)
    class(jt4_decoder), intent(inout) :: this
    logical, intent(in) :: used
    integer, intent(in) :: utc
    real, intent(in) :: sync
    real, intent(in) :: dt
    integer, intent(in) :: freq
    logical, intent(in) :: flip
    character(len=1) :: cused, csync
    character*80 line
    cused = '.'
    csync = '*'
    if (used) cused = '$'
    if (flip) csync = '$'
    line = ' '
    write(line, 1000) cused, utc, sync, dt, freq, csync
1000 format(a1,i5.4,f6.1,f6.2,i6,1x,a1)
    call emit(1, line, 0, dt, freq, sync, utc, 0)
  end subroutine on_average

  subroutine fstr(src, n, dst)
    character(kind=c_char), intent(in) :: src(*)
    integer, intent(in) :: n
    character(len=*), intent(out) :: dst
    integer :: i
    dst = ' '
    do i = 1, n
       if (src(i) == c_null_char) exit
       dst(i:i) = src(i)
    end do
  end subroutine fstr

  ! Un periodo come decoder.f90 in jt9.exe (newdat, nfsample = 12000).
  integer(c_int) function jt4w_decode(id2, npts, nutc, nfqso, ntol, ndepth, minsync, minw, nsubmode, &
       nclearave, mycall, hiscall, hisgrid, datadir, cb, user) bind(C, name='jt4w_decode')
    integer(c_short), intent(in) :: id2(*)
    integer(c_int), value :: npts, nutc, nfqso, ntol, ndepth, minsync, minw, nsubmode, nclearave
    character(kind=c_char), intent(in) :: mycall(*), hiscall(*), hisgrid(*), datadir(*)
    type(c_funptr), value :: cb
    type(c_ptr), value :: user
    character(len=12) :: my12, his12
    character(len=6) :: grid6
    integer :: jz, n, listutc(10)
    call setup()
    call set_datadir(datadir)
    call fstr(mycall, 12, my12)
    call fstr(hiscall, 12, his12)
    call fstr(hisgrid, 6, grid6)
    j4_id2 = 0
    n = min(npts, NZ12)
    j4_id2(1:n) = id2(1:n)
    jz = 52*12000
    call wav11(j4_id2, jz, j4_dd)
    call c_f_procpointer(cb, j4_cb)
    j4_user = user
    j4_nutc = nutc
    listutc = 0
    call gj4%decode(on_decoded, j4_dd, jz, nutc, nfqso, ntol, 0.0, 0.0, .false., ndepth, nclearave /= 0, &
         minsync, minw, nsubmode, my12, his12, grid6, 0, listutc, on_average)
    j4_cb => null()
    jt4w_decode = 0
  end function jt4w_decode

  ! gen4(msg0, ichk, msgsent, itone, itype)
  subroutine jt4w_gen4(msg, ichk, msgsent, itone, itype) bind(C, name='jt4w_gen4')
    character(kind=c_char), intent(in) :: msg(22)
    integer(c_int), value :: ichk
    character(kind=c_char), intent(out) :: msgsent(22)
    integer(c_int), intent(out) :: itone(206), itype
    character(len=22) :: m, s
    integer :: i
    do i = 1, 22
       m(i:i) = msg(i)
    end do
    s = ' '
    call gen4(m, ichk, s, itone, itype)
    do i = 1, 22
       msgsent(i) = s(i:i)
    end do
  end subroutine jt4w_gen4

  subroutine jt4w_encode4(msg, ncode) bind(C, name='jt4w_encode4')
    character(kind=c_char), intent(in) :: msg(22)
    integer(c_int), intent(out) :: ncode(206)
    character(len=22) :: m
    integer :: i
    do i = 1, 22
       m(i:i) = msg(i)
    end do
    call encode4(m, ncode)
  end subroutine jt4w_encode4

  subroutine jt4w_extract4(sym0, ncount, decoded) bind(C, name='jt4w_extract4')
    real(c_float), intent(in) :: sym0(207)
    integer(c_int), intent(out) :: ncount
    character(kind=c_char), intent(out) :: decoded(22)
    character(len=22) :: d
    integer :: i
    call extract4(sym0, ncount, d)
    do i = 1, 22
       decoded(i) = d(i:i)
    end do
  end subroutine jt4w_extract4

  ! wav11 su npts campioni (npts <= 60*12000): dd riceve npts*11025/12000 campioni
  integer(c_int) function jt4w_wav11(id2, npts, dd) bind(C, name='jt4w_wav11')
    integer(c_short), intent(in) :: id2(*)
    integer(c_int), value :: npts
    real(c_float), intent(out) :: dd(*)
    integer :: n
    call setup()
    j4_id2 = 0
    n = min(npts, NZ12)
    j4_id2(1:n) = id2(1:n)
    call wav11(j4_id2, n, j4_dd)
    dd(1:n) = j4_dd(1:n)
    jt4w_wav11 = n
  end function jt4w_wav11

  integer(c_int) function jt4w_lpf1(dd, jz, dat) bind(C, name='jt4w_lpf1')
    integer(c_int), value :: jz
    real(c_float), intent(in) :: dd(jz)
    real(c_float), intent(out) :: dat(jz)
    integer :: jz2
    call setup()
    call lpf1(dd, jz, dat, jz2)
    jt4w_lpf1 = jz2
  end function jt4w_lpf1

  subroutine jt4w_sync4(dat, jz, ntol, nfqso, mode4, minwidth, dtx, dfx, snrx, snrsync, flip, width) &
       bind(C, name='jt4w_sync4')
    integer(c_int), value :: jz, ntol, nfqso, mode4, minwidth
    real(c_float), intent(in) :: dat(jz)
    real(c_float), intent(out) :: dtx, dfx, snrx, snrsync, flip, width
    call setup()
    call sync4(dat, jz, ntol, nfqso, 4, mode4, minwidth, dtx, dfx, snrx, snrsync, flip, width)
  end subroutine jt4w_sync4

  ! decode4 senza ricerca profonda (ndepth senza il bit 32); restituisce anche rsymbol(207,7)
  subroutine jt4w_decode4(dat, npts, dtx, nfreq, flip, mode4, ndepth, minw, decoded, nfano, ich, rsym) &
       bind(C, name='jt4w_decode4')
    integer(c_int), value :: npts, nfreq, mode4, ndepth, minw
    real(c_float), intent(in) :: dat(npts)
    real(c_float), value :: dtx, flip
    character(kind=c_char), intent(out) :: decoded(22)
    integer(c_int), intent(out) :: nfano, ich
    real(c_float), intent(out) :: rsym(207, 7)
    character(len=22) :: d, deep
    character(len=12) :: my12, his12
    character(len=6) :: grid6
    real :: qual
    integer :: i
    call setup()
    my12 = ' '
    his12 = ' '
    grid6 = ' '
    deep = ' '
    call decode4(dat, npts, dtx, nfreq, flip, mode4, iand(ndepth, not(32)), 0, minw, my12, his12, grid6, &
         d, nfano, deep, qual, ich)
    do i = 1, 22
       decoded(i) = d(i:i)
    end do
    rsym = rsymbol
  end subroutine jt4w_decode4

  subroutine jt4w_getsnr(dat, npts, mode4, dtx, decoded, nsnr) bind(C, name='jt4w_getsnr')
    integer(c_int), value :: npts, mode4
    real(c_float), intent(in) :: dat(npts)
    real(c_float), value :: dtx
    character(kind=c_char), intent(in) :: decoded(22)
    integer(c_int), intent(out) :: nsnr
    character(len=22) :: d
    integer :: i
    call setup()
    do i = 1, 22
       d(i:i) = decoded(i)
    end do
    call getsnr(dat, npts, mode4, dtx, d, nsnr)
  end subroutine jt4w_getsnr

  subroutine jt4w_deep4(sym0, neme, flip, mycall, hiscall, hisgrid, datadir, decoded, qual) bind(C, name='jt4w_deep4')
    real(c_float), intent(in) :: sym0(206)
    integer(c_int), value :: neme
    real(c_float), value :: flip
    character(kind=c_char), intent(in) :: mycall(*), hiscall(*), hisgrid(*), datadir(*)
    character(kind=c_char), intent(out) :: decoded(22)
    real(c_float), intent(out) :: qual
    character(len=12) :: my12, his12
    character(len=6) :: grid6
    character(len=22) :: d
    integer :: i
    call setup()
    call set_datadir(datadir)
    call fstr(mycall, 12, my12)
    call fstr(hiscall, 12, his12)
    call fstr(hisgrid, 6, grid6)
    call deep4(sym0, neme, flip, my12, his12, grid6, d, qual)
    do i = 1, 22
       decoded(i) = d(i:i)
    end do
  end subroutine jt4w_deep4

end module jt4_capi
