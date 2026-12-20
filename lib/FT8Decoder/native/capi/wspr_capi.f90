! wspr_capi.f90 - API C per la trasmissione WSPR di WSJT-X 3.0.2 (genwspr, wqencode) e l'OSD di wsprd.
module wspr_capi
  use iso_c_binding
  implicit none

contains

  subroutine wsprw_genwspr(msg, itone) bind(C, name='wsprw_genwspr')
    character(kind=c_char), intent(in) :: msg(22)
    integer(c_int), intent(out) :: itone(162)
    character*22 message, msgsent
    integer i
    do i = 1, 22
      message(i:i) = msg(i)
    enddo
    call genwspr(message, msgsent, itone)
  end subroutine wsprw_genwspr

  subroutine wsprw_wqencode(msg, ntype, data0) bind(C, name='wsprw_wqencode')
    character(kind=c_char), intent(in) :: msg(22)
    integer(c_int), intent(out) :: ntype
    integer(c_signed_char), intent(out) :: data0(11)
    character*22 message
    integer*1 d(11)
    integer i
    do i = 1, 22
      message(i:i) = msg(i)
    enddo
    d = 0
    call wqencode(message, ntype, d)
    data0 = d
  end subroutine wsprw_wqencode

  subroutine wsprw_encode232(dat, symbol) bind(C, name='wsprw_encode232')
    integer(c_signed_char), intent(in) :: dat(11)
    integer(c_signed_char), intent(out) :: symbol(162)
    integer*1 d(13), s(206)
    d = 0
    d(1:11) = dat
    s = 0
    call encode232(d, 162, s)
    call inter_wspr(s, 1)
    symbol = s(1:162)
  end subroutine wsprw_encode232

  subroutine wsprw_osd(ss, ndeep, cw, nhardmin, dmin) bind(C, name='wsprw_osd')
    real(c_float), intent(in) :: ss(162)
    integer(c_int), value :: ndeep
    integer(c_signed_char), intent(out) :: cw(162)
    integer(c_int), intent(out) :: nhardmin
    real(c_float), intent(out) :: dmin
    integer*1 apmask(162), c(162)
    real s(162)
    integer nd, nh
    real dm
    apmask = 0
    s = ss
    nd = ndeep
    call osdwspr(s, apmask, nd, c, nh, dm)
    cw = c
    nhardmin = nh
    dmin = dm
  end subroutine wsprw_osd

end module wspr_capi
